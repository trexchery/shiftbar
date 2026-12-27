"""The licences of what the app ships inside: Python, its packages, and the .NET runtime with its own notices."""

from importlib.metadata import distribution
from pathlib import Path
import shutil
import subprocess
import sys
import sysconfig

PACKAGES = ("rumps", "pyobjc-core", "pyobjc-framework-Cocoa", "py2app")


def main(folder: Path) -> None:
    folder.mkdir(parents=True, exist_ok=True)
    shutil.copyfile(Path(sysconfig.get_path("stdlib")) / "LICENSE.txt", folder / "python-LICENSE.txt")
    sdk = subprocess.run(["dotnet", "--list-sdks"], capture_output=True, text=True, check=True).stdout.splitlines()[-1]
    dotnet = Path(sdk[sdk.index("[") + 1:sdk.rindex("]")]).parent
    for name in ("LICENSE.txt", "ThirdPartyNotices.txt"):
        shutil.copyfile(dotnet / name, folder / f"dotnet-{name}")
    for name in PACKAGES:
        package = distribution(name)
        files = [f for f in package.files or () if ".dist-info" in str(f) and Path(f).name.upper().startswith(("LICEN", "COPYING"))]
        text = "\n\n".join(Path(package.locate_file(f)).read_text(encoding="utf-8", errors="replace") for f in files)
        about = package.metadata
        said = about.get("License-Expression") or about.get("License") or ", ".join(c for c in about.get_all("Classifier") or () if "License" in c)
        (folder / f"{name}-LICENSE.txt").write_text(f"{name} {package.version}\n{said}\n\n{text}", encoding="utf-8")
    print("licences:", ", ".join(sorted(p.name for p in folder.iterdir())))


if __name__ == "__main__":
    main(Path(sys.argv[1]))
