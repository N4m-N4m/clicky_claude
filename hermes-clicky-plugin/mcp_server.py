"""MCP server exposing Clicky's desktop tools to Claude (Claude Code, the Claude
desktop app, or Clicky's own agent tasks).

Run it with ``python hermes-clicky-plugin/clicky_mcp.py`` (stdio transport).

Tools:
  look      screenshot(s) of the user's screen, as images Claude can see
  point     fly Clicky's blue cursor to a spot on a screenshot
  act       click, type, press keys, open apps/URLs, focus windows
  windows   list the open app windows
  inspect   read an app window's controls through UI Automation (background)
  control   press / fill / toggle / select a control without the mouse or keyboard
  plan      show the task's numbered steps in Clicky; the user starts it or not
  guide     hand a "show me how" request to Clicky, which walks the user through it step by step
  approve   permission-prompt tool for Claude Code (--permission-prompt-tool)

Safety is enforced here, not left to the model:
  * every action is checked by the permission tier (CLICKY_PERMISSION_TIER,
    default confirmBeforeAction) and the keyword safety policy;
  * "block" never executes (credentials, payments, purchases, destructive);
  * "requireConfirmation" asks the user in the running Clicky app (Allow/Deny
    window). If Clicky is not running, the action is denied;
  * with CLICKY_REQUIRE_PLAN=1 (tasks the user started in Clicky), nothing that
    changes anything (act, control, any permission prompt) runs until the user
    started a plan shown with the plan tool. Looking and reading stay open.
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
AskPlan = Callable[..., tuple[bool, str, "list[str] | None"]]
StartGuide = Callable[[str, bool], tuple[bool, str]]

ACTION_TYPES = ("click", "doubleClick", "typeText", "hotkey", "openApplication", "openUrl", "focusWindow")


def _default_bridge_call(method: str, params: dict[str, Any]) -> dict[str, Any]:
    try:
        return ClickyBridgeClient().call(method, params)
    except ClickyBridgeError as exc:
        return {"ok": False, "status": exc.code, "error": exc.to_dict()}


def pipe_name() -> str:
    return r"\\.\pipe\ClickyCommands-" + os.environ.get("USERNAME", "")


def _send_to_clicky(request: dict[str, Any], pipe: str | None, retries: int,
                    allowed: str, denied: str, not_running: str) -> tuple[bool, str]:
    """One command over Clicky's pipe; (ok, message). Retries while every pipe instance is busy."""
    ok, message, _ = _send_to_clicky_reply(request, pipe, retries, allowed, denied, not_running)
    return ok, message


def _send_to_clicky_reply(request: dict[str, Any], pipe: str | None, retries: int,
                          allowed: str, denied: str, not_running: str) -> tuple[bool, str, dict[str, Any]]:
    """Like _send_to_clicky, also returning Clicky's whole reply (a plan's approved skills)."""
    line = json.dumps(request) + "\n"
    last_error = ""
    for _ in range(retries):
        try:
            with open(pipe or pipe_name(), "r+b", buffering=0) as handle:
                handle.write(line.encode("utf-8"))
                reply = b""
                while not reply.endswith(b"\n"):
                    chunk = handle.read(4096)
                    if not chunk:
                        break
                    reply += chunk
            data = json.loads(reply.decode("utf-8") or "{}")
            if data.get("ok"):
                return True, allowed, data
            return False, str(data.get("error") or denied), data
        except FileNotFoundError:
            return False, not_running, {}
        except OSError as exc:  # all pipe instances busy: wait and retry
            last_error = str(exc)
            time.sleep(0.2)
    return False, f"could not reach Clicky: {last_error}", {}


def ask_user_via_clicky(action: str, detail: str, *, pipe: str | None = None, retries: int = 10) -> tuple[bool, str]:
    """Shows Clicky's Allow/Deny window. Returns (allowed, message)."""
    return _send_to_clicky({"command": "confirm", "text": action, "detail": detail}, pipe, retries,
                           "allowed by the user", "denied by the user",
                           "Clicky is not running, so nobody can approve this action")


def ask_plan_via_clicky(summary: str, steps: str, skills: list[str] | None = None, *, pipe: str | None = None,
                        retries: int = 10) -> tuple[bool, str, list[str] | None]:
    """Shows the plan in Clicky (Start task / Not now, a tick box per skill it names).
    Returns (started, message, approved skills or None when the plan named none)."""
    request: dict[str, Any] = {"command": "plan", "text": summary, "detail": steps}
    if skills:
        request["skills"] = skills
    ok, message, data = _send_to_clicky_reply(request, pipe, retries,
                                              "started by the user", "the user did not start this plan",
                                              "Clicky is not running, so nobody can start this plan")
    approved = data.get("skills")
    return ok, message, ([str(s) for s in approved] if isinstance(approved, list) else (list(skills) if skills and ok else None))


def start_guide_via_clicky(goal: str, speak: bool = False, *, pipe: str | None = None, retries: int = 10) -> tuple[bool, str]:
    """Asks Clicky to run a step-by-step guide for goal. Returns (started, message)."""
    return _send_to_clicky({"command": "guide", "text": goal, "speak": bool(speak)}, pipe, retries,
                           "Clicky started the guide", "Clicky could not start the guide",
                           "Clicky is not running, so it cannot guide the user")


PLAN_REQUIRED = ("not done: no approved plan yet. first call plan with a one-line summary, the numbered "
                 "steps and the task's size, and wait for the user to start it.")


def plan_required() -> bool:
    return os.environ.get("CLICKY_REQUIRE_PLAN") == "1"


def format_plan(steps: list[str], size: str) -> str:
    """"1. …\n2. …\n\nSize: …" as the user reads it in Clicky."""
    lines = [f"{i}. {s.strip()}" for i, s in enumerate((s for s in steps if s and s.strip()), start=1)]
    text = "\n".join(lines)
    if size.strip():
        text += f"\n\nSize: {size.strip()}"
    return text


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


UIA_ACTIONS = ("invoke", "setValue", "toggle", "select", "expand", "collapse", "scrollIntoView", "focus", "read")

# UI Automation actions are gated as the input they stand in for, so the
# permission tiers and safety keywords apply exactly as they do to act.
UIA_GATE_ACTION = {
    "invoke": "click", "toggle": "click", "select": "click", "expand": "click", "collapse": "click",
    "scrollIntoView": "click", "setValue": "typeText", "focus": "focusWindow",
}


def describe_control(action: str, label: str, value: str = "") -> str:
    """One plain sentence for the Allow/Deny window."""
    if action == "setValue":
        shown = value if len(value) <= 80 else value[:77] + "…"
        return f"Set {label} to “{shown}”"
    verbs = {"invoke": "Press", "toggle": "Toggle", "select": "Select", "expand": "Expand",
             "collapse": "Collapse", "scrollIntoView": "Scroll to", "focus": "Focus"}
    return f"{verbs.get(action, action)} {label}"


def _format_element(element_id: str, e: dict[str, Any]) -> str:
    indent = "  " * min(int(e.get("depth") or 0), 20)
    parts = [f"{indent}[{element_id}] {e.get('controlType', '')}"]
    if e.get("name"):
        parts.append(f"“{e['name']}”")
    if e.get("automationId"):
        parts.append(f"id={e['automationId']}")
    if e.get("value") not in (None, ""):
        parts.append(f"value=“{e['value']}”")
    for key in ("toggle", "expand"):
        if e.get(key):
            parts.append(f"{key}={e[key]}")
    if e.get("selected"):
        parts.append("selected")
    if e.get("password"):
        parts.append("password")
    if e.get("enabled") is False:
        parts.append("disabled")
    if e.get("offscreen"):
        parts.append("offscreen")
    if e.get("actions"):
        parts.append("{" + ",".join(e["actions"]) + "}")
    return " ".join(parts)


class ClickyMcp:
    """The tool logic, independent of the MCP transport so it can be tested."""

    def __init__(self, bridge_call: BridgeCall | None = None, ask_user: AskUser | None = None,
                 ask_plan: AskPlan | None = None, require_plan: bool | None = None,
                 start_guide: StartGuide | None = None):
        self._bridge = bridge_call or _default_bridge_call
        self._ask_user = ask_user or ask_user_via_clicky
        self._ask_plan = ask_plan or ask_plan_via_clicky
        self._start_guide = start_guide or start_guide_via_clicky
        self._require_plan = plan_required() if require_plan is None else require_plan
        self._plan_started = False
        # element id -> (name, control type) from the last inspect, so control
        # refuses to act when the window changed under that id.
        self._seen: dict[str, tuple[str, str]] = {}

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

    # -- plan -------------------------------------------------------------

    def plan(self, summary: str, steps: list[str], size: str = "", skills: list[str] | None = None) -> str:
        """Shows the plan in Clicky; once started, changing tools may run."""
        steps = [s for s in (steps or []) if s and s.strip()]
        if not summary.strip() or not steps:
            return "a plan needs a one-line summary and at least one step"
        named = [s.strip() for s in (skills or []) if s and s.strip()]
        answer = (self._ask_plan(summary.strip(), format_plan(steps, size), named) if named
                  else self._ask_plan(summary.strip(), format_plan(steps, size)))
        started, message = answer[0], answer[1]
        approved = answer[2] if len(answer) > 2 else None
        if not started:
            return (f"not started: {message}. do not change anything; finish by telling the user what "
                    "you would have done and that they can ask again.")
        self._plan_started = True
        out = "started: the user approved this plan. do the steps; each action may still ask to be allowed."
        if named:
            approved = approved if approved is not None else named
            declined = [s for s in named if s not in approved]
            if approved:
                out += " skills approved: " + ", ".join(approved) + "."
            if declined:
                out += " do not use these skills (the user said no): " + ", ".join(declined) + "."
        return out

    # -- guide --------------------------------------------------------------

    def guide(self, goal: str, speak: bool = False) -> str:
        """Hands a "show me how" request to Clicky, which runs its step-by-step guide."""
        if not goal or not goal.strip():
            return "a guide needs the goal: what the user wants to do, in one self-contained sentence"
        started, message = self._start_guide(goal.strip(), bool(speak))
        if not started:
            return f"no guide: {message}."
        return ("guide started: Clicky now shows the steps on screen, checks each one as the user does it and "
                "rewrites the plan when something goes differently. do not point, click or explain the steps "
                "yourself meanwhile; tell the user to follow Clicky's card.")

    def _needs_plan(self) -> bool:
        return self._require_plan and not self._plan_started

    # -- act --------------------------------------------------------------

    def act(self, action_type: str, *, target: str = "", text: str = "", keys: list[str] | None = None,
            url: str = "", x: int | None = None, y: int | None = None, screen: int = 1, reason: str = "") -> str:
        if action_type not in ACTION_TYPES:
            return f"unsupported action {action_type!r}; use one of {', '.join(ACTION_TYPES)}"
        if self._needs_plan():
            return PLAN_REQUIRED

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

    # -- apps: UI Automation, in the background ----------------------------

    def windows(self) -> str:
        """The open app windows, one per line: handle, app, title."""
        result = self._bridge("clicky.listWindows", {})
        if result.get("ok") is False:
            return "could not list windows: " + json.dumps(result.get("error") or result.get("status"))
        lines = []
        for w in result.get("windows") or []:
            flags = [f for f, on in (("in front", w.get("foreground")), ("minimized", w.get("minimized"))) if on]
            suffix = f"  ({', '.join(flags)})" if flags else ""
            lines.append(f"{w.get('handle')}  {w.get('process')}  “{w.get('title')}”{suffix}")
        if not lines:
            return "no app windows are open"
        lines.append("pass a handle (or app name / title) to inspect.")
        return "\n".join(lines)

    def inspect(self, window: str, query: str = "", max_depth: int = 12, max_elements: int = 400) -> str:
        """An app window's controls as an indented outline with element ids for control."""
        params: dict[str, Any] = {"window": window, "maxDepth": max_depth, "maxElements": max_elements}
        if query:
            params["query"] = query
        result = self._bridge("clicky.inspectWindow", params)
        if result.get("ok") is False:
            return "could not inspect: " + json.dumps(result.get("error") or result.get("status"))

        info = result.get("window") or {}
        handle = info.get("handle", "")
        lines = [f"window {handle}  {info.get('process', '')}  “{info.get('title', '')}”"]
        for e in result.get("elements") or []:
            element_id = f"{handle}:{e.get('path', '')}"
            self._seen[element_id] = (e.get("name") or "", e.get("controlType") or "")
            lines.append(_format_element(element_id, e))
        if result.get("truncated"):
            lines.append("(more controls not shown: use query to filter, or a larger max_elements)")
        if len(lines) == 1:
            lines.append("no matching controls. This app may not expose UI Automation: use look and act instead.")
        return "\n".join(lines)

    def control(self, element: str, action: str, value: str = "", reason: str = "") -> str:
        """Drives one control from inspect through UI Automation, without the mouse or keyboard."""
        if action not in UIA_ACTIONS:
            return f"unsupported action {action!r}; use one of {', '.join(UIA_ACTIONS)}"
        name, control_type = self._seen.get(element, ("", ""))
        params: dict[str, Any] = {"element": element, "action": action}
        if element in self._seen:
            params["expectName"] = name
            params["expectControlType"] = control_type
        if action == "setValue":
            params["value"] = value

        if action != "read" and self._needs_plan():
            return PLAN_REQUIRED
        if action != "read":
            label = f"{control_type} “{name}”".strip() if name or control_type else element
            proposal = {"id": f"clicky-uia-{uuid.uuid4().hex[:12]}", "actionType": UIA_GATE_ACTION[action],
                        "targetLabel": f"{name} {control_type}".strip(), "inputPreview": value,
                        "reason": reason}
            if element in self._seen:
                # The bridge re-checks name and type before acting, so the
                # target is exact; unseen ids stay low-confidence (asks first).
                proposal["confidence"] = 1.0
            decision, why = _gate(proposal)
            if decision == "block":
                return f"blocked, not executed: {why}. ask the user to do this step themselves."
            if decision == "requireConfirmation":
                detail = f"Reason: {reason}" if reason else "No reason given"
                allowed, message = self._ask_user(describe_control(action, label, value), detail)
                if not allowed:
                    return f"not executed: {message}. do not retry the same action unless the user asks."

        result = self._bridge("clicky.uiaAction", params)
        if result.get("ok") is False:
            error = result.get("error") or {}
            return f"{error.get('code') or result.get('status')}: {error.get('message') or json.dumps(error)}"
        out = f"done: {result.get('action')}"
        if result.get("element"):
            out += "\nnow: " + _format_element(element, result["element"])
        if result.get("text") is not None:
            out += "\n--- text ---\n" + result["text"]
        return out

    # -- approve (Claude Code permission prompts) --------------------------

    def approve(self, tool_name: str, tool_input: dict[str, Any]) -> str:
        """Claude Code --permission-prompt-tool contract: returns the decision JSON as text."""
        if self._needs_plan():
            return json.dumps({"behavior": "deny", "message": PLAN_REQUIRED})
        summary = summarize_tool_use(tool_name, tool_input)
        allowed, message = self._ask_user(summary, f"Claude wants to use {tool_name}")
        if allowed:
            return json.dumps({"behavior": "allow", "updatedInput": tool_input})
        return json.dumps({"behavior": "deny", "message": message})


SERVER_INSTRUCTIONS = """Clicky is the user's desktop companion: it can see their screen, point at things and
guide them. When the user wants to be shown how to do something in an app (show me, walk me
through, teach me, demo, showcase), hand it to Clicky with the guide tool instead of pointing
or clicking yourself: Clicky's guide shows each step on a card, points at it and checks the
user did it. Use point only to show where a single thing is, and act/control only to do the
work for the user."""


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
    server = FastMCP("clicky", instructions=SERVER_INSTRUCTIONS)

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
        the user where one thing is. Does not click. To show the user how to do something
        (several steps, a demo, a walkthrough), use guide instead."""
        return core.point(x, y, screen, label)

    @server.tool()
    def guide(goal: str, speak: bool = False) -> str:
        """Hand the user over to Clicky for a step-by-step guide. Use this whenever the user
        asks you to show, demonstrate, walk them through, teach or showcase how to do
        something in an app on their screen ("show me how to…", "showcase this with
        clicky"): Clicky plans the steps, shows one at a time on its card, points at each
        target and checks that the user did it. goal = what the user wants to get done, one
        self-contained sentence naming the app and the result (e.g. "In Blender, add a
        bevel modifier to the selected cube and set its width to 0.1 m"). speak = read
        the steps aloud. Returns once the guide is running; don't point or explain the
        steps yourself afterwards."""
        return core.guide(goal, speak)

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
    def windows() -> str:
        """List the open app windows (handle, app, title). Use with inspect to work
        inside an app without screenshots."""
        return core.windows()

    @server.tool()
    def inspect(window: str, query: str = "", max_depth: int = 12, max_elements: int = 400) -> str:
        """Read an open app's controls through Windows UI Automation: an indented outline of
        buttons, fields, menus, lists and text with their values, states and the actions each
        supports, plus an element id for control. window = a handle from windows, an app name
        (e.g. "notepad") or part of the title. query filters by name/id/type/value. Works on
        background and covered windows. Apps that draw their own UI (games, Blender, some
        Electron apps) expose little: use look and act for those."""
        return core.inspect(window, query, max_depth, max_elements)

    @server.tool()
    def control(element: str, action: str, value: str = "", reason: str = "") -> str:
        """Drive one control from inspect in the background, without moving the mouse or
        typing. action: invoke (press a button/menu item/link), setValue (fill a text field
        or slider with value), toggle, select, expand, collapse, scrollIntoView, focus, or
        read (the control's full text, no permission needed). Always give a short reason.
        Actions follow the same Allow/Deny and safety rules as act; password fields are
        never filled. Inspect again after acting to see the new state."""
        return core.control(element, action, value, reason)

    @server.tool()
    def plan(summary: str, steps: list[str], size: str = "", skills: list[str] | None = None) -> str:
        """Show the user your plan before changing anything: summary = the task in one line,
        steps = what you will do, in order, in plain words, size = how big it is ("small: a few
        clicks", "large: edits 12 files"), skills = the user's skills you want to use for it (names).
        The user starts it or not in Clicky, and may untick skills; the answer lists the approved
        ones. Until a plan is started, act, control and other changing tools are refused when
        Clicky requires a plan."""
        return core.plan(summary, steps, size, skills)

    @server.tool()
    def approve(tool_name: str, input: dict, tool_use_id: str = "") -> str:
        """Permission prompt for Claude Code (--permission-prompt-tool mcp__clicky__approve):
        asks the user in Clicky whether a tool call may run."""
        return core.approve(tool_name, input)

    return server
