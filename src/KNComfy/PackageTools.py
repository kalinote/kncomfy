"""Helper embedded in KNComfy. Run with -I -B -S and a private working directory."""
import json
import os
from pathlib import Path
import sys

base = Path(sys.executable).resolve().parent
if base.name.lower() == "scripts":
    base = base.parent
site = base / "Lib" / "site-packages"
sys.path.append(str(site))

from pip._vendor.packaging import tags, utils
from pip._vendor.packaging.requirements import Requirement
from pip._vendor.packaging.specifiers import SpecifierSet
from pip._vendor.packaging.version import Version, InvalidVersion


def versions(name):
    # Only stable, non-yanked wheels matching the target interpreter and platform.
    from time import sleep
    from urllib.error import HTTPError
    from urllib.request import urlopen
    from http.client import HTTPException
    for attempt in range(3):
        try:
            with urlopen("https://pypi.org/pypi/" + name + "/json", timeout=25) as response:
                project = json.load(response)
            break
        except (OSError, HTTPException, ValueError) as exc:
            if isinstance(exc, HTTPError) and exc.code == 404:
                sys.exit("PyPI 没有此包，请核对完整包名。")
            if attempt == 2:
                sys.exit("无法读取 PyPI 版本列表，请检查网络后重试。" + str(exc))
            sleep(1 << attempt)
    if utils.canonicalize_name(project["info"]["name"]) != name:
        sys.exit("PyPI 返回的项目与请求不一致。")
    allowed = set(tags.sys_tags())
    py = ".".join(map(str, sys.version_info[:3]))
    results = []
    for text, files in project["releases"].items():
        try:
            ver = Version(text)
        except InvalidVersion:
            continue
        if ver.is_prerelease or ver.is_devrelease:
            continue
        for f in files:
            if f["yanked"] or f["packagetype"] != "bdist_wheel":
                continue
            try:
                if py not in SpecifierSet(f.get("requires_python") or ""):
                    continue
                key, wheel_ver, _, supported = utils.parse_wheel_filename(f["filename"])
            except ValueError:
                continue
            if allowed.intersection(supported) and key == name and wheel_ver == ver:
                results.append(ver)
                break
    print(json.dumps([str(v) for v in sorted(set(results), reverse=True)]))


def translation_wheel(source):
    # Only the SHA-256 pinned, pure-Python googletrans-py 4.0.0 archive.
    # Copy the module and license, never extract paths or execute setup.py.
    import base64
    import hashlib
    import tarfile
    import zipfile
    root = "googletrans-py-4.0.0/"
    info = "googletrans_py-4.0.0.dist-info/"
    dest = "googletrans_py-4.0.0-py3-none-any.whl"
    records = []

    def write(name, data):
        wheel.writestr(zipfile.ZipInfo(name), data)
        digest = base64.urlsafe_b64encode(hashlib.sha256(data).digest()).rstrip(b"=").decode()
        records.append(f"{name},sha256={digest},{len(data)}\n")

    with tarfile.open(source, "r:gz") as archive, zipfile.ZipFile(dest, "x") as wheel:
        for module in ["__init__", "client", "constants", "gtoken", "models", "urls", "utils"]:
            path = f"googletrans/{module}.py"
            write(path, archive.extractfile(root + path).read())
        write(info + "LICENSE", archive.extractfile(root + "LICENSE").read())
        write(info + "METADATA", b"Metadata-Version: 2.1\nName: googletrans-py\nVersion: 4.0.0\n"
              b"License: MIT\nRequires-Python: >=3.7\nRequires-Dist: httpx>=0.22.0\nRequires-Dist: h2>=4,<5\n\n")
        write(info + "WHEEL", b"Wheel-Version: 1.0\nGenerator: KNComfy\nRoot-Is-Purelib: true\nTag: py3-none-any\n")
        wheel.writestr(zipfile.ZipInfo(info + "RECORD"), ("".join(records) + info + "RECORD,,\n").encode())
    print(dest)


def check_records(names):
    # pip uninstall also follows console-script paths in RECORD. Reject outside targets.
    import importlib.metadata as metadata
    for name in names:
        dist = metadata.distribution(name)
        if not dist.files or dist.read_text("RECORD") is None:
            raise ValueError("Missing wheel RECORD: " + name)
        for file in dist.files:
            path = Path(dist.locate_file(file)).resolve()
            if not path.is_relative_to(base) or path.is_dir():
                raise ValueError("Invalid RECORD path: " + name)


def conflicts():
    # pip's resolver only sees requested packages and their dependencies.
    # Also check installed consumers and active plugin manifests before copying.
    edges = json.loads(Path("consumers.json").read_text(encoding="utf-8"))
    plan = json.loads(Path("plan.json").read_text(encoding="utf-8"))
    versions = {utils.canonicalize_name(i["metadata"]["name"]): i["metadata"]["version"]
                for i in plan["install"]}
    problems = []
    for edge in edges:
        if edge["Name"] not in versions or (not edge["Project"] and edge["Owner"] in versions):
            continue
        ver = versions[edge["Name"]]
        if not Requirement(edge["Requirement"]).specifier.contains(ver, prereleases=True):
            problems.append(f'{edge["Owner"]}  ·  {edge["Requirement"]}  ←  {ver}')
    print("\n".join(problems))


command, *args = sys.argv[1:]
if command == "versions":
    versions(args[0])
elif command == "translation":
    translation_wheel(args[0])
elif command == "records":
    check_records(args)
elif command == "conflicts":
    conflicts()
elif command == "pip":
    from pip._internal.cli.main import main
    sys.exit(main(["--isolated", "--no-input", "--disable-pip-version-check", "--no-cache-dir", *args]))
else:
    raise ValueError("Unknown operation")
