import importlib.util
import json
import os
import sys
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[1]


def load_plugin_package():
    spec = importlib.util.spec_from_file_location(
        "hermes_clicky_plugin_mcp_tests",
        ROOT / "__init__.py",
        submodule_search_locations=[str(ROOT)],
    )
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


plugin = load_plugin_package()
mcp_server = importlib.import_module(plugin.__name__ + ".mcp_server")


class FakeBridge:
    def __init__(self):
        self.calls = []

    def __call__(self, method, params):
        self.calls.append((method, params))
        if method == "clicky.observeScreen":
            return {
                "ok": True,
                "displays": [
                    {"id": "d1", "isCursorScreen": False},
                    {"id": "d2", "isCursorScreen": True},
                ],
                "images": [{"displayId": "d2", "width": 1920, "height": 1080, "mime": "image/jpeg", "data": "QUJD"}],
            }
        if method == "clicky.pointToTarget":
            return {"ok": True, "physical": {"x": 2500, "y": 300, "displayId": "d2"}}
        if method == "clicky.executeAction":
            return {"ok": True, "status": "executed"}
        if method == "clicky.listWindows":
            return {"ok": True, "windows": [
                {"handle": "0x1A2B", "process": "notepad", "title": "notes.txt - Notepad", "foreground": True},
            ]}
        if method == "clicky.inspectWindow":
            return {"ok": True, "window": {"handle": "0x1A2B", "process": "notepad", "title": "notes.txt - Notepad"},
                    "elements": [
                        {"path": "", "depth": 0, "controlType": "Window", "name": "notes.txt - Notepad", "actions": []},
                        {"path": "0.1", "depth": 2, "controlType": "Button", "name": "Save", "actions": ["invoke"]},
                        {"path": "0.2", "depth": 2, "controlType": "Button", "name": "Delete file", "actions": ["invoke"]},
                        {"path": "0.3", "depth": 2, "controlType": "Edit", "name": "Text editor",
                         "value": "hello", "actions": ["setValue", "read"]},
                    ], "truncated": False}
        if method == "clicky.uiaAction":
            return {"ok": True, "status": "executed", "action": params["action"],
                    "element": {"path": "0.3", "depth": 2, "controlType": "Edit", "name": "Text editor"},
                    "text": "hello world" if params["action"] == "read" else None}
        raise AssertionError(method)

    def methods(self):
        return [m for m, _ in self.calls]


class FakeUser:
    def __init__(self, allow):
        self.allow = allow
        self.asked = []

    def __call__(self, action, detail):
        self.asked.append((action, detail))
        return (self.allow, "allowed" if self.allow else "denied by the user")


class ClickyMcpTests(unittest.TestCase):
    def setUp(self):
        # Backstop: if anything bypasses the fake bridge, it hits a command
        # that always fails instead of the real input-executing bridge.
        self.env = mock.patch.dict(os.environ, {
            "CLICKY_PERMISSION_TIER": "confirmBeforeAction",
            "CLICKY_BRIDGE_COMMAND": "exit 3",
        })
        self.env.start()
        self.addCleanup(self.env.stop)

    def test_look_numbers_screens_by_display_order_and_returns_images(self):
        bridge = FakeBridge()
        text, images = mcp_server.ClickyMcp(bridge, FakeUser(True)).look()
        self.assertIn("screen 2 (cursor is here): 1920x1080", text)
        self.assertEqual(images, [("QUJD", "image/jpeg")])
        self.assertEqual(bridge.calls[0][1]["imageMode"], "base64")
        self.assertTrue(bridge.calls[0][1]["includeCursorScreenOnly"])

    def test_point_sends_agent_coordinates_as_pointing_response(self):
        bridge = FakeBridge()
        result = mcp_server.ClickyMcp(bridge, FakeUser(True)).point(100, 200, screen=2, label="save")
        self.assertIn("pointed at save", result)
        params = bridge.calls[0][1]
        intent = json.loads(params["pointingResponse"])["pointIntent"]
        self.assertEqual((intent["x"], intent["y"], intent["screen"]), (100, 200, 2))
        self.assertTrue(params["renderOverlay"])

    def test_click_shows_cursor_asks_user_then_executes_at_physical_point(self):
        bridge = FakeBridge()
        user = FakeUser(True)
        result = mcp_server.ClickyMcp(bridge, user).act("click", target="Save", x=100, y=200, screen=2, reason="save the file")
        self.assertTrue(result.startswith("done"), result)
        self.assertEqual(bridge.methods(), ["clicky.pointToTarget", "clicky.executeAction"])
        self.assertEqual(user.asked[0][0], "Click “Save” at the blue cursor")
        proposal = bridge.calls[1][1]["proposal"]
        self.assertEqual(proposal["coordinates"], {"x": 2500, "y": 300, "displayId": "d2"})
        self.assertTrue(proposal["requiresConfirmation"])
        self.assertTrue(bridge.calls[1][1]["confirmationResponse"]["approved"])

    def test_denied_action_never_reaches_executor(self):
        bridge = FakeBridge()
        result = mcp_server.ClickyMcp(bridge, FakeUser(False)).act("typeText", text="hello", reason="greet")
        self.assertIn("not executed", result)
        self.assertNotIn("clicky.executeAction", bridge.methods())

    def test_credentials_are_blocked_without_asking(self):
        bridge = FakeBridge()
        user = FakeUser(True)
        result = mcp_server.ClickyMcp(bridge, user).act("typeText", text="my password is hunter2")
        self.assertIn("blocked", result)
        self.assertEqual(user.asked, [])
        self.assertNotIn("clicky.executeAction", bridge.methods())

    def test_purchase_is_blocked(self):
        bridge = FakeBridge()
        result = mcp_server.ClickyMcp(bridge, FakeUser(True)).act("click", target="Place order", x=1, y=1)
        self.assertIn("blocked", result)
        self.assertNotIn("clicky.executeAction", bridge.methods())

    def test_observe_tier_blocks_every_action(self):
        with mock.patch.dict(os.environ, {"CLICKY_PERMISSION_TIER": "observe"}):
            bridge = FakeBridge()
            result = mcp_server.ClickyMcp(bridge, FakeUser(True)).act("openApplication", target="notepad")
        self.assertIn("blocked", result)
        self.assertNotIn("clicky.executeAction", bridge.methods())

    def test_open_url_is_allowed_through_confirmation(self):
        bridge = FakeBridge()
        result = mcp_server.ClickyMcp(bridge, FakeUser(True)).act("openUrl", url="https://example.com", reason="docs")
        self.assertTrue(result.startswith("done"), result)

    def test_unknown_action_is_rejected(self):
        result = mcp_server.ClickyMcp(FakeBridge(), FakeUser(True)).act("rm_rf")
        self.assertIn("unsupported action", result)

    def test_approve_returns_claude_code_permission_json(self):
        allowed = json.loads(mcp_server.ClickyMcp(FakeBridge(), FakeUser(True)).approve("Bash", {"command": "ls"}))
        self.assertEqual(allowed, {"behavior": "allow", "updatedInput": {"command": "ls"}})
        user = FakeUser(False)
        denied = json.loads(mcp_server.ClickyMcp(FakeBridge(), user).approve("Write", {"file_path": "C:/x.txt"}))
        self.assertEqual(denied["behavior"], "deny")
        self.assertEqual(user.asked[0][0], "Write C:/x.txt")

    def test_windows_lists_handles_apps_and_titles(self):
        text = mcp_server.ClickyMcp(FakeBridge(), FakeUser(True)).windows()
        self.assertIn("0x1A2B  notepad  “notes.txt - Notepad”  (in front)", text)

    def test_inspect_outlines_controls_with_element_ids(self):
        bridge = FakeBridge()
        text = mcp_server.ClickyMcp(bridge, FakeUser(True)).inspect("notepad", query="save")
        self.assertIn("[0x1A2B:0.1] Button “Save” {invoke}", text)
        self.assertIn("value=“hello”", text)
        self.assertEqual(bridge.calls[0][1]["query"], "save")

    def test_control_asks_then_acts_with_the_inspected_name_and_type(self):
        bridge = FakeBridge()
        user = FakeUser(True)
        core = mcp_server.ClickyMcp(bridge, user)
        core.inspect("notepad")
        result = core.control("0x1A2B:0.1", "invoke", reason="save the notes")
        self.assertTrue(result.startswith("done: invoke"), result)
        self.assertEqual(user.asked[0][0], "Press Button “Save”")
        params = bridge.calls[-1][1]
        self.assertEqual((params["expectName"], params["expectControlType"]), ("Save", "Button"))

    def test_control_denied_never_reaches_the_app(self):
        bridge = FakeBridge()
        core = mcp_server.ClickyMcp(bridge, FakeUser(False))
        core.inspect("notepad")
        result = core.control("0x1A2B:0.3", "setValue", value="hi", reason="write")
        self.assertIn("not executed", result)
        self.assertNotIn("clicky.uiaAction", bridge.methods())

    def test_control_blocks_destructive_targets_without_asking(self):
        bridge = FakeBridge()
        user = FakeUser(True)
        core = mcp_server.ClickyMcp(bridge, user)
        core.inspect("notepad")
        result = core.control("0x1A2B:0.2", "invoke", reason="tidy up")
        self.assertIn("blocked", result)
        self.assertEqual(user.asked, [])
        self.assertNotIn("clicky.uiaAction", bridge.methods())

    def test_control_read_needs_no_permission(self):
        bridge = FakeBridge()
        user = FakeUser(False)
        result = mcp_server.ClickyMcp(bridge, user).control("0x1A2B:0.3", "read")
        self.assertIn("hello world", result)
        self.assertEqual(user.asked, [])

    def test_control_observe_tier_blocks(self):
        with mock.patch.dict(os.environ, {"CLICKY_PERMISSION_TIER": "observe"}):
            bridge = FakeBridge()
            result = mcp_server.ClickyMcp(bridge, FakeUser(True)).control("0x1A2B:0.1", "invoke")
        self.assertIn("blocked", result)
        self.assertNotIn("clicky.uiaAction", bridge.methods())

    def test_control_rejects_unknown_actions(self):
        result = mcp_server.ClickyMcp(FakeBridge(), FakeUser(True)).control("0x1A2B:0.1", "drag")
        self.assertIn("unsupported action", result)

    def test_ask_user_denies_when_clicky_is_not_running(self):
        allowed, message = mcp_server.ask_user_via_clicky("x", "y", pipe=r"\\.\pipe\clicky-test-nobody-home")
        self.assertFalse(allowed)
        self.assertIn("not running", message)

    # -- plan before acting (tasks the user started) --------------------------

    def test_required_plan_blocks_changes_until_started_but_not_looking(self):
        bridge, user, planner = FakeBridge(), FakeUser(True), FakeUser(True)
        core = mcp_server.ClickyMcp(bridge, user, ask_plan=planner, require_plan=True)

        self.assertIn("no approved plan", core.act("typeText", text="hi", reason="greet"))
        self.assertIn("no approved plan", core.control("hwnd:1.0.3", "setValue", "hi"))
        self.assertEqual("deny", json.loads(core.approve("Bash", {"command": "dir"}))["behavior"])
        self.assertNotIn("clicky.executeAction", bridge.methods())
        self.assertEqual(user.asked, [])
        core.look()  # looking stays open, so the agent can work out the plan

        result = core.plan("Turn the logo into a vector", ["Select the logo", "Trace it", "Fill it with the swatch"],
                           "small: about 5 clicks")
        self.assertIn("started", result)
        self.assertEqual(planner.asked[0][0], "Turn the logo into a vector")
        self.assertEqual(planner.asked[0][1],
                         "1. Select the logo\n2. Trace it\n3. Fill it with the swatch\n\nSize: small: about 5 clicks")
        self.assertIn("done", core.act("typeText", text="hi", reason="greet"))  # each action still asks
        self.assertEqual(len(user.asked), 1)

    def test_a_plan_the_user_does_not_start_keeps_everything_blocked(self):
        core = mcp_server.ClickyMcp(FakeBridge(), FakeUser(True), ask_plan=FakeUser(False), require_plan=True)
        self.assertIn("not started", core.plan("Delete old files", ["Find them", "Delete them"]))
        self.assertIn("no approved plan", core.act("typeText", text="hi"))
        self.assertIn("needs a one-line summary", core.plan("", []))

    def test_without_the_requirement_nothing_waits_for_a_plan(self):
        with mock.patch.dict(os.environ, {"CLICKY_REQUIRE_PLAN": ""}):
            core = mcp_server.ClickyMcp(FakeBridge(), FakeUser(True))
        self.assertIn("done", core.act("typeText", text="hi", reason="greet"))


    # -- skills in the plan --------------------------------------------------

    def test_plan_passes_skills_and_names_the_ones_the_user_declined(self):
        asked = []

        def planner(summary, steps, skills=None):
            asked.append(skills)
            return True, "started by the user", ["image-gen"]

        core = mcp_server.ClickyMcp(FakeBridge(), FakeUser(True), ask_plan=planner, require_plan=True)
        result = core.plan("Make a poster", ["Draft it", "Render it"], "small", ["image-gen", "blender-addon-dev"])
        self.assertEqual(asked, [["image-gen", "blender-addon-dev"]])
        self.assertIn("skills approved: image-gen", result)
        self.assertIn("do not use these skills (the user said no): blender-addon-dev", result)

    # -- guide hand-over -----------------------------------------------------

    def test_guide_hands_the_goal_to_clicky(self):
        started = []
        core = mcp_server.ClickyMcp(FakeBridge(), FakeUser(True),
                                    start_guide=lambda goal, speak: (started.append((goal, speak)) or (True, "ok")))
        result = core.guide("  In Blender, add a bevel to the cube  ", speak=True)
        self.assertEqual(started, [("In Blender, add a bevel to the cube", True)])
        self.assertIn("guide started", result)
        self.assertIn("needs the goal", core.guide(" "))

    def test_guide_reports_when_clicky_is_not_running(self):
        started, message = mcp_server.start_guide_via_clicky("x", pipe=r"\.\pipe\clicky-test-nobody-home")
        self.assertFalse(started)
        self.assertIn("not running", message)


if __name__ == "__main__":
    unittest.main()
