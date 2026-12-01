"""Entry point: python hermes-clicky-plugin/clicky_mcp.py  (MCP over stdio).

The plugin folder name has a hyphen, so it is loaded as a package by path
(the same way the tests load it) before the server module is imported.
"""

import importlib.util
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent


def _load_package():
    spec = importlib.util.spec_from_file_location(
        "hermes_clicky_plugin", ROOT / "__init__.py", submodule_search_locations=[str(ROOT)]
    )
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


def _use_repo_bridge_if_unset():
    """Point at the repo's built Windows bridge unless CLICKY_BRIDGE_COMMAND is set.
    Only this entry point does this: the bridge executes real input."""
    import os
    import platform

    if os.environ.get("CLICKY_BRIDGE_COMMAND") or platform.system() != "Windows":
        return
    # Newest build wins: sorting by name would put net8.0 after net10.0.
    builds = sorted((ROOT.parent / "windows" / "src" / "Clicky.Bridge" / "bin" / "Release").glob("net*/Clicky.Bridge.exe"),
                    key=lambda p: p.stat().st_mtime)
    if builds:
        os.environ["CLICKY_BRIDGE_COMMAND"] = f'"{builds[-1]}"'


if __name__ == "__main__":
    _use_repo_bridge_if_unset()
    _load_package()
    from hermes_clicky_plugin.mcp_server import build_server

    build_server().run()
