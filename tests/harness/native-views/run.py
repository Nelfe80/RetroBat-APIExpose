"""Run the Windows API probe inside one disposable RetroBat installation."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import xml.etree.ElementTree as ET

sys.path.insert(0, str(Path("bench-source/tests/launch-bench").resolve()))
from pair import Frontend, evidence, fingerprint, get_build, http_json, prepare, stop_ra, wait_for

KEYS = {"a": 13, "b": 8, "select": 27, "x": 120, "y": 121, "up": 1073741906,
        "down": 1073741905, "left": 1073741904, "right": 1073741903}
THEME = """<theme><formatVersion>7</formatVersion><view name="basic,system">
<rectangle name="roomBadge" extra="true"><pos>0.58 0.24</pos><size>0.24 0.14</size>
<color>F01169</color><visible>{external:nelfeplay.game.available}</visible><zIndex>80</zIndex></rectangle>
<text name="roomTitle" extra="true"><pos>0.54 0.46</pos><size>0.40 0.18</size><fontSize>0.08</fontSize>
<text>{external:nelfeplay.game.title}</text><color>11FFF1</color><zIndex>81</zIndex></text></view></theme>"""


def main():
    bench = Path(os.environ["RUNNER_TEMP"]) / "launch-bench"
    root, result = bench / "host", bench / "evidence"
    result.mkdir(exist_ok=True)
    run = os.environ["ES_RUN"]
    binary = bench / "frontend-build"
    get_build("Nelfe80/emulationstation", run, "EmulationStation-native-frontend-integration-Windows-x64", binary)
    exe = next(binary.rglob("emulationstation.exe"))
    digest = fingerprint(exe)
    assert next(binary.rglob("SHA256SUMS.txt")).read_text(encoding="utf-8-sig").split()[0].lower() == digest.lower()
    (result / "frontend.json").write_text(json.dumps({"run": run, "sha256": digest}), encoding="utf-8")
    shutil.copy2(exe, root / "emulationstation/emulationstation.exe")
    rom = prepare(root, 55481)
    config = root / "emulationstation/.emulationstation"
    keys = ET.Element("inputList")
    keyboard = ET.SubElement(keys, "inputConfig", type="keyboard", deviceName="Keyboard", deviceGUID="-1")
    for name, key in KEYS.items():
        ET.SubElement(keyboard, "input", name=name, type="key", id=str(key), value="1")
    ET.ElementTree(keys).write(config / "es_input.cfg", encoding="utf-8", xml_declaration=True)
    settings = ET.parse(config / "es_settings.cfg")
    for name, value in {"InvertButtons": "false", "GameOptionsAtNorth": "false"}.items():
        for old in settings.getroot().findall(f"./*[@name='{name}']"):
            settings.getroot().remove(old)
        ET.SubElement(settings.getroot(), "bool", name=name, value=value)
    settings.write(config / "es_settings.cfg", encoding="utf-8", xml_declaration=True)
    (rom.parent / "theme.xml").write_text(THEME, encoding="utf-8")
    frontend = Frontend(root, rom, result)
    origin = None
    try:
        def selected():
            try:
                page = http_json("/events")
            except (ConnectionError, TimeoutError):
                return None
            state = page.get("state", {})
            pick = (state.get("selection") or {}).get("args", [])
            if ((state.get("availability") or {}).get("event") == "frontend-ready" and len(pick) == 5
                    and pick[0] == "gamelist" and pick[3] == "nes" and Path(pick[4]) == rom):
                return page
        origin = wait_for(selected, "ES selected the fixture cartridge", [("ES", frontend.proc)], seconds=60)
        dll = Path(os.environ["RUNNER_TEMP"]) / "viewprobe/RetroBat.Api.Tests.dll"
        handle = subprocess.run(["dotnet", str(dll), str(rom), str(result), str(frontend.proc.pid)],
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=240)
        output = handle.stdout.decode("utf-8", errors="replace")
        (result / "probe.log").write_text(output, encoding="utf-8")
        print(output, flush=True)
        handle.check_returncode()
    finally:
        try:
            if origin:
                page = http_json(f"/events?epoch={origin['epoch']}&after={origin['latest']}")
                (result / "events.json").write_text(json.dumps(page, indent=2), encoding="utf-8")
        finally:
            stop_ra(55481)
            frontend.proc.terminate()
            frontend.proc.wait(timeout=10)
            evidence(root, result, "frontend")


if __name__ == "__main__":
    main()
