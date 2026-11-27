"""MCP server exposing Clicky's desktop tools to Claude (Claude Code, the Claude
desktop app, or Clicky's own agent tasks).

Run it with ``python hermes-clicky-plugin/clicky_mcp.py`` (stdio transport).

Tools:
  look      screenshot(s) of the user's screen, as images Claude can see
  point     fly Clicky's blue cursor to a spot on a screenshot
  act       click, type, press keys, open apps/URLs, focus windows
  approve   permission-prompt tool for Claude Code (--permission-prompt-tool)

Safety is enforced here, not left to the model:
  * every action is checked by the permission tier (CLICKY_PERMISSION_TIER,
    default confirmBeforeAction) and the keyword safety policy;
  * "block" never executes (credentials, payments, purchases, destructive);
  * "requireConfirmation" asks the user in the running Clicky app (Allow/Deny
    window). If Clicky is not running, the action is denied.
"""

from __future__ import annotations

import json
import os
import time
import uuid
from collections.abc import Callable
from typing import Any

from . import tools
from .bridge_client import ClickyBridgeClient, ClickyBridgeError
from .permission_policy import evaluate_permission_for_action, resolve_active_permission_tier
from .safety_policy import evaluate_safety_policy

BridgeCall = Callable[[str, dict[str, Any]], dict[str, Any]]
AskUser = Callable[[str, str], tuple[bool, str]]

ACTION_TYPES = ("click", "doubleClick", "typeText", "hotkey", "openApplication", "openUrl", "focusWindow")


def _default_bridge_call(method: str, params: dict[str, Any]) -> dict[str, Any]:
    try:
        return ClickyBridgeClient().call(method, params)
    except ClickyBridgeError as exc:
        return {"ok": False, "status": exc.code, "error": exc.to_dict()}


def pipe_name() -> str:
    return r"\\.\pipe\ClickyCommands-" + os.environ.get("USERNAME", "")


def ask_user_via_clicky(action: str, detail: str, *, pipe: str | None = None, retries: int = 10) -> tuple[bool, str]:
    """Shows Clicky's Allow/Deny window. Returns (allowed, message)."""
    request = json.dumps({"command": "confirm", "text": action, "detail": detail}) + "\n"
    last_error = ""
    for _ in range(retries):
        try:
            with open(pipe or pipe_name(), "r+b", buffering=0) as handle:
                handle.write(request.encode("utf-8"))
                reply = b""
                while not reply.endswith(b"\n"):
                    chunk = handle.read(4096)
                    if not chunk:
                        break
                    reply += chunk
            data = json.loads(reply.decode("utf-8") or "{}")
            if data.get("ok"):
                return True, "allowed by the user"
            return False, str(data.get("error") or "denied by the user")
        except FileNotFoundError:
            return False, "Clicky is not running, so nobody can approve this action"
        except OSError as exc:  # all pipe instances busy: wait and retry
            last_error = str(exc)
            time.sleep(0.2)
    return False, f"could not reach Clicky: {last_error}"


def _gate(proposal: dict[str, Any]) -> tuple[str, str]:
    """Combines permission tier and safety policy into allow / requireConfirmation / block."""
    tier = resolve_active_permission_tier()
    permission = evaluate_permission_for_action(tier, proposal)
    safety = evaluate_safety_policy(proposal)
    decisions = (permission["decision"], safety["decision"])
    if "block" in decisions:
        reason = safety["reason"] if safety["decision"] == "block" else permission["reason"]
        return "block", reason
    if "requireConfirmation" in decisions:
        reason = safety["reason"] if safety["decision"] == "requireConfirmation" else permission["reason"]
        return "requireConfirmation", reason
    return "allow", permission["reason"]


def describe_action(action_type: str, args: dict[str, Any]) -> str:
    """One plain sentence naming the action, for the Allow/Deny window."""
    target = args.get("target") or ""
    if action_type in ("click", "doubleClick"):
        verb = "Double-click" if action_type == "doubleClick" else "Click"
        where = f" “{target}”" if target else ""
        return f"{verb}{where} at the blue cursor"
    if action_type == "typeText":
        text = str(args.get("text") or "")
        shown = text if len(text) <= 80 else text[:77] + "…"
        return f"Type “{shown}”"
    if action_type == "hotkey":
        return "Press " + "+".join(args.get("keys") or [])
    if action_type == "openApplication":
        return f"Open {target}"
    if action_type == "openUrl":
        return f"Open {args.get('url') or target} in the browser"
    if action_type == "focusWindow":
        return f"Switch to the window “{target}”"
    return f"{action_type} {target}".strip()


class ClickyMcp:
    """The tool logic, independent of the MCP transport so it can be tested."""

    def __init__(self, bridge_call: BridgeCall | None = None, ask_user: AskUser | None = None):
        self._bridge = bridge_call or _default_bridge_call
        self._ask_user = ask_user or ask_user_via_clicky

    # -- look -------------------------------------------------------------

    def look(self, all_screens: bool = False) -> tuple[str, list[tuple[str, str]]]:
        """Returns (summary text, [(base64, mime)]) for the cursor screen or all screens."""
        result = self._bridge("clicky.observeScreen", {
            "imageMode": "base64",
            "includeCursorScreenOnly": not all_screens,
            "maxBase64Bytes": 8_000_000,
        })
        if result.get("ok") is False:
            return "could not capture the screen: " + json.dumps(result.get("error")), []

        displays = result.get("displays") or []
        index_by_id = {d.get("id"): i + 1 for i, d in enumerate(displays)}
        lines = []
        images: list[tuple[str, str]] = []
        for image in result.get("images") or []:
            number = index_by_id.get(image.get("displayId"), 1)
            cursor = next((d.get("isCursorScreen") for d in displays if d.get("id") == image.get("displayId")), False)
            lines.append(
                f"screen {number}{' (cursor is here)' if cursor else ''}: "
                f"{image.get('width')}x{image.get('height')} pixels"
            )
            if image.get("data"):
                images.append((image["data"], image.get("mime") or "image/jpeg"))
        lines.append("use these pixel coordinates (origin top-left) and screen numbers with point and act.")
        return "\n".join(lines), images

    # -- point ------------------------------------------------------------

    def _locate(self, x: int, y: int, screen: int, label: str, render: bool) -> dict[str, Any]:
        response = json.dumps({
            "spokenText": "",
            "pointIntent": {"kind": "point", "x": int(x), "y": int(y), "screen": int(screen),
                            "label": label or "here", "confidence": "high"},
        })
        return self._bridge("clicky.pointToTarget", {
            "target": label or "point",
            "renderOverlay": render,
            "pointingResponse": response,
        })

    def point(self, x: int, y: int, screen: int = 1, label: str = "") -> str:
        result = self._locate(x, y, screen, label, render=True)
        if not result.get("ok"):
            return "could not point: " + json.dumps(result.get("error") or result.get("status"))
        return f"pointed at {label or 'the spot'} (desktop {result['physical']['x']},{result['physical']['y']})"

    # -- act --------------------------------------------------------------

    def act(self, action_type: str, *, target: str = "", text: str = "", keys: list[str] | None = None,
            url: str = "", x: int | None = None, y: int | None = None, screen: int = 1, reason: str = "") -> str:
        if action_type not in ACTION_TYPES:
            return f"unsupported action {action_type!r}; use one of {', '.join(ACTION_TYPES)}"

        args: dict[str, Any] = {"actionType": action_type, "target": target, "reason": reason,
                                "proposalId": f"clicky-mcp-{uuid.uuid4().hex[:12]}"}
        if action_type == "typeText":
            args["text"] = text
        if action_type == "hotkey":
            args["keys"] = keys or []
        if action_type == "openUrl":
            args["url"] = url or target

        if action_type in ("click", "doubleClick"):
            if x is None or y is None:
                return "click needs x and y (screenshot pixels from look) and the screen number"
            located = self._locate(x, y, screen, target, render=True)  # shows where it will click
            if not located.get("ok"):
                return "could not locate that spot: " + json.dumps(located.get("error") or located.get("status"))
            args["position"] = located["physical"]

        proposal = {"id": args["proposalId"], "actionType": action_type, "targetLabel": target,
                    "inputPreview": text, "reason": reason, "url": args.get("url", "")}
        decision, why = _gate(proposal)
        if decision == "block":
            return f"blocked, not executed: {why}. ask the user to do this step themselves."

        if decision == "requireConfirmation":
            # The user sees what and why in plain words; the policy wording
            # ("requires user confirmation: …") stays in the tool result.
            detail = f"Reason: {reason}" if reason else "No reason given"
            allowed, message = self._ask_user(describe_action(action_type, args), detail)
            if not allowed:
                return f"not executed: {message}. do not retry the same action unless the user asks."
            args["requiresConfirmation"] = True
            args["confirmationApproved"] = True

        result = json.loads(tools.execute_clicky_action(args, bridge_call=self._bridge))
        if result.get("ok") is False:
            return "action failed: " + json.dumps(result.get("error") or result.get("status"))
        return f"done: {describe_action(action_type, args)}. look again to check the result."

    # -- approve (Claude Code permission prompts) --------------------------

    def approve(self, tool_name: str, tool_input: dict[str, Any]) -> str:
        """Claude Code --permission-prompt-tool contract: returns the decision JSON as text."""
        summary = summarize_tool_use(tool_name, tool_input)
        allowed, message = self._ask_user(summary, f"Claude wants to use {tool_name}")
        if allowed:
            return json.dumps({"behavior": "allow", "updatedInput": tool_input})
        return json.dumps({"behavior": "deny", "message": message})


def summarize_tool_use(tool_name: str, tool_input: dict[str, Any]) -> str:
    def clip(value: Any, limit: int = 160) -> str:
        text = str(value)
        return text if len(text) <= limit else text[: limit - 1] + "…"

    if tool_name == "Bash":
        return "Run: " + clip(tool_input.get("command", ""))
    if tool_name in ("Write", "Edit", "MultiEdit", "NotebookEdit"):
        return f"{tool_name} {clip(tool_input.get('file_path') or tool_input.get('notebook_path') or '')}"
    if tool_name in ("WebFetch",):
        return "Fetch " + clip(tool_input.get("url", ""))
    if tool_name.startswith("mcp__"):
        return f"{tool_name.split('__')[-1]}: {clip(json.dumps(tool_input, ensure_ascii=False))}"
    return f"{tool_name}: {clip(json.dumps(tool_input, ensure_ascii=False))}"


def build_server(core: ClickyMcp | None = None):
    """Creates the FastMCP server. Imported lazily so tests don't need the mcp package."""
    from mcp.server.fastmcp import FastMCP, Image

    core = core or ClickyMcp()
    server = FastMCP("clicky")

    @server.tool()
    def look(all_screens: bool = False) -> list:
        """See the user's screen. Returns a screenshot of the screen with the cursor
        (or every screen with all_screens=true) plus each screen's number and pixel size.
        Call this before point or act, and again after acting to check the result."""
        summary, images = core.look(all_screens)
        out: list = [summary]
        for data, mime in images:
            import base64
            out.append(Image(data=base64.b64decode(data), format=mime.split("/")[-1]))
        return out

    @server.tool()
    def point(x: int, y: int, screen: int = 1, label: str = "") -> str:
        """Fly Clicky's blue cursor to pixel (x, y) of a screenshot from look, to show
        the user where something is. Does not click."""
        return core.point(x, y, screen, label)

    @server.tool()
    def act(action_type: str, target: str = "", text: str = "", keys: list[str] | None = None,
            url: str = "", x: int | None = None, y: int | None = None, screen: int = 1, reason: str = "") -> str:
        """Do something on the user's computer. action_type is one of:
        click / doubleClick (x, y, screen from look; target = what it is),
        typeText (text), hotkey (keys, e.g. ["CTRL","S"]), openApplication (target = app name),
        openUrl (url, https only), focusWindow (target = window title).
        Always give a short reason. Most actions ask the user to Allow first; some
        (passwords, payments, purchases, deleting) are always blocked."""
        return core.act(action_type, target=target, text=text, keys=keys, url=url, x=x, y=y,
                        screen=screen, reason=reason)

    @server.tool()
    def approve(tool_name: str, input: dict, tool_use_id: str = "") -> str:
        """Permission prompt for Claude Code (--permission-prompt-tool mcp__clicky__approve):
        asks the user in Clicky whether a tool call may run."""
        return core.approve(tool_name, input)

    return server
