#!/usr/bin/env python3
"""Build and verify the standalone Unity Mod Manager release."""
import hashlib
import json
import os
from pathlib import Path
import subprocess
import time
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo

ROOT = Path(__file__).resolve().parents[1]
BUILD = ROOT / "src/DvMp/bin/Release/net48"
FILES = ("Info.json", "DvMp.dll", "DvMp.Api.dll", "DvMp.Core.dll",
         "DvMp.Transport.LiteNet.dll", "LiteNetLib.dll",
         "mpapi/MultiplayerAPI.dll", "mpapi/DvMp.Mpapi.dll")
NOTICES = ("LICENSE", "NOTICE", "LICENSE-Multiplayer.txt", "LICENSE-LiteNetLib.txt")


def build_time():
    """The ZIP date for this build. Set SOURCE_DATE_EPOCH to reproduce an archive.

    Unity Mod Manager names its cached copy of a mod's DLL by file date alone.
    Two releases with the same date leave players running the older DLL.
    """
    when = time.gmtime(int(os.environ.get("SOURCE_DATE_EPOCH") or time.time()))[:6]
    if when[0] < 2027:
        raise ValueError("Release files need a current date")
    return when


def package(build, out):
    payload = {f"DvMp/{name}": (build / name).read_bytes() for name in FILES}
    for name in ("Info.json", "DvMp.Preload.dll"):
        payload[f"0DvMpPreload/{name}"] = (build / "preload" / name).read_bytes()
    for name in NOTICES:
        payload[f"DvMp/{name}"] = (ROOT / name).read_bytes()
    for folder in ("DvMp", "0DvMpPreload"):
        info = json.loads(payload[f"{folder}/Info.json"])
        if info["Id"] != folder or f"{folder}/{info['AssemblyName']}" not in payload:
            raise ValueError(f"Wrong manifest for {folder}")
    version = json.loads(payload["DvMp/Info.json"])["Version"]
    if "Repository" in json.loads(payload["DvMp/Info.json"]):
        raise ValueError("This two-folder package requires manual updates")
    filename = f"DvMp-{version}.zip"
    release = json.loads((ROOT / "repository.json").read_bytes())["Releases"][0]
    if (release["Version"] != version or release["Id"] != "DvMp"
            or not release["DownloadUrl"].endswith(f"/v{version}/{filename}")):
        raise ValueError("Release metadata and package versions differ")
    for name, data in payload.items():
        # The upstream NuGet binary contains the author's original PDB path.
        if name == "DvMp/LiteNetLib.dll":
            expected = "6ee5987f440de32f20f79ecb8b6e464282599802ab6efc13ed36172feca5aae5"
            if hashlib.sha256(data).hexdigest() != expected:
                raise ValueError("Expected unmodified LiteNetLib 1.3.1 net471")
            continue
        if name.endswith(".dll") and (not data.startswith(b"MZ") or any(
                marker in data for marker in (b"TestDriver", b"TestConfig", b"ModTestContext",
                                              b"DvMp.ApiProbe", b"TestIgnoreRerails", b"LoadShovelForTest", b"/home/"))):
            raise ValueError(f"Invalid or development DLL in {name}")
    write_archive(out / filename, payload, build_time())


def write_archive(path, payload, when):
    path.parent.mkdir(parents=True, exist_ok=True)
    temp = path.with_suffix(".tmp")
    with ZipFile(temp, "w") as archive:
        for name, data in sorted(payload.items()):
            entry = ZipInfo(name, when)
            entry.external_attr = 0o100644 << 16
            archive.writestr(entry, data, compress_type=ZIP_DEFLATED)
    with ZipFile(temp) as archive:
        if archive.namelist() != sorted(payload) or any(archive.read(k) != v for k, v in payload.items()):
            raise ValueError("Archive verification failed")
    temp.replace(path)
    digest = hashlib.sha256(path.read_bytes()).hexdigest()
    path.with_suffix(".zip.sha256").write_text(f"{digest}  {path.name}\n")
    print(digest, path)


if __name__ == "__main__":
    subprocess.run(["dotnet", "build", "src/DvMp", "-c", "Release", "-p:PublicRelease=true"],
                   cwd=ROOT, check=True)
    package(BUILD, ROOT / "dist")
