"""Build with `bash macos/build-macos.sh`; no alias/system Python dependency."""

from pathlib import Path
from setuptools import setup


ROOT = Path(__file__).resolve().parent.parent
setup(
    name="Shiftbar",
    version="0.10.0",
    app=[str(ROOT / "macos" / "main.py")],
    options={
        "py2app": {
            "arch": "arm64",
            "argv_emulation": False,
            "no_chdir": True,
            "packages": ["claude_swap", "textual", "rumps", "truststore"],
            "includes": ["AppKit", "Foundation", "objc"],
            "excludes": ["tkinter", "pytest", "setuptools", "pip"],
            "extra_scripts": [str(ROOT / "macos" / "cswap.py")],
            "iconfile": str(ROOT / "build" / "macos" / "shiftbar.icns"),
            "resources": [
                str(ROOT / "assets" / "shiftbar.png"),
                str(ROOT / "LICENSE"),
            ],
            "plist": {
                "CFBundleName": "Shiftbar",
                "CFBundleDisplayName": "Shiftbar",
                "CFBundleIdentifier": "com.shiftbar.app",
                "CFBundleShortVersionString": "0.10.0",
                "LSUIElement": True,
                "LSMinimumSystemVersion": "12.0",
                "NSHighResolutionCapable": True,
                "NSAppleEventsUsageDescription": "A click on an agent's window brings its terminal tab to the front.",
                "NSLocalNetworkUsageDescription": "Finds your other computer when you click Connect a computer.",
                "NSHumanReadableCopyright": "trexchery, MIT",
            },
        }
    },
)
