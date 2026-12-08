"""Run the Windows API probe inside one disposable RetroBat installation."""
import json
import os
from pathlib import Path
import shutil
import socket
import time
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


def prepare_bezel_run(root, bench):
    # The netplay fixture runs in a small GDI window. Exercise the cabinet display at native
    # size with the same verified software OpenGL used by the frontend on this runner.
    station = root / "emulationstation"
    retroarch = root / "emulators/retroarch"
    driver = next(path for path in (bench / "mesa").rglob("opengl32.dll") if path.parent.name == "x64")
    for dll in driver.parent.glob("*.dll"):
        shutil.copy2(dll, retroarch)
    build = bench / "launcher-build"
    get_build("Nelfe80/emulatorlauncher", os.environ["LAUNCHER_RUN"], "emulatorLauncher-windows", build)
    for name in ["emulatorLauncher.exe", "EmulatorLauncher.Common.dll", "emulatorLauncher.session-v1.sha256"]:
        shutil.copy2(next(build.rglob(name)), station / name)
    expected_hash = (station / "emulatorLauncher.session-v1.sha256").read_text(encoding="utf-8-sig").strip()
    assert fingerprint(station / "emulatorLauncher.exe") == expected_hash.lower()
    file = station / ".emulationstation/es_settings.cfg"
    tree = ET.parse(file)
    for key, value in {"video_driver": "gl", "video_fullscreen": "true", "video_windowed_fullscreen": "true"}.items():
        tree.getroot().find(f"./*[@name='global.retroarch.{key}']").set("value", value)
    tree.write(file, encoding="utf-8", xml_declaration=True)


def set_colorset(root, name):
    path = root / "emulationstation/.emulationstation/es_settings.cfg"
    tree = ET.parse(path)
    for entry in tree.getroot().findall("./*[@name='ThemeColorSet']"):
        tree.getroot().remove(entry)
    ET.SubElement(tree.getroot(), "string", name="ThemeColorSet", value=name)
    tree.write(path, encoding="utf-8", xml_declaration=True)


def verify_artwork_setting(root, rom, result, dll, cwd):
    # This is the disposable cabinet's actual API plugin and installed ES theme.
    settings = cwd / "appsettings.json"
    original = settings.read_bytes() if settings.exists() else None
    image = root / "decorations/nelfeplay-multiplayer/games/nes" / (rom.stem + ".png")
    try:
        hashes = []
        for palette, branded, name in [("blue", False, "carbon-blue"), ("gray", False, "carbon-gray"),
                                      ("gray", True, "nelfeplay"), ("gray", False, "carbon-restored")]:
            set_colorset(root, palette)
            settings.write_text(json.dumps({"ApiExpose": {"NelfePlay": {"UseNelfePlayArtwork": branded}}}), encoding="utf-8")
            subprocess.run(["dotnet", str(dll), "--carbon-bezel", str(rom), "combat"], cwd=cwd, check=True)
            hashes.append(fingerprint(image))
            shutil.copyfile(image, result / ("versus-" + name + ".png"))
        assert len(set(hashes[:3])) == 3 and hashes[1] == hashes[3], hashes
    finally:
        if original is None:
            settings.unlink(missing_ok=True)
        else:
            settings.write_bytes(original)


def verify_game_bezel(root, rom, result, dll, cwd, kind):
    subprocess.run(["dotnet", str(dll), "--carbon-bezel", str(rom), kind], cwd=cwd, check=True)
    es = root / "emulationstation"
    image_dir = root / "decorations/nelfeplay-multiplayer/games/nes"
    png = image_dir / (rom.stem + ".png")
    info = json.loads(png.with_suffix(".info").read_text(encoding="utf-8-sig"))
    assert min(info["left"], info["right"]) > 0
    emulator = subprocess.Popen([str(es / "emulatorLauncher.exe"), "-system", "nes", "-emulator", "libretro",
        "-core", "nestopia", "-rom", str(rom), "-bezel", "nelfeplay-multiplayer"], cwd=es,
        env={**os.environ, "GALLIUM_DRIVER": "llvmpipe"})
    def playing():
        try:
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
                sock.settimeout(.4)
                sock.sendto(b"GET_STATUS\n", ("127.0.0.1", 55481))
                return "PLAYING" in sock.recv(4096).decode(errors="replace")
        except OSError:
            return False
    def config(path):
        return {k.strip(): v.strip().strip('"') for line in path.read_text(encoding="utf-8-sig", errors="replace").splitlines()
                if "=" in line and not line.lstrip().startswith("#") for k,v in [line.split("=", 1)]}
    try:
        wait_for(playing, "RetroArch is running the cartridge with the " + kind + " bezel", [("launcher", emulator)])
        retroarch = root / "emulators/retroarch"
        settings = config(retroarch / "retroarch.cfg")
        assert settings.get("input_overlay_enable") == "true", settings.get("input_overlay")
        overlay_cfg = retroarch / settings["input_overlay"]
        overlay = config(overlay_cfg)
        assert overlay.get("overlay0_full_screen") == "true", overlay
        assert settings["aspect_ratio_index"] == "23", settings["aspect_ratio_index"]  # RetroArch custom viewport
        viewport = {k: int(settings["custom_viewport_" + k]) for k in ("x", "y", "width", "height")}
        assert viewport == {"x": info["left"], "y": info["top"], "width": info["width"] - info["left"] - info["right"],
                            "height": info["height"] - info["top"] - info["bottom"]}, (viewport, info)
        active_png = overlay_cfg.parent / overlay["overlay0_overlay"]
        assert fingerprint(active_png) == fingerprint(png), (active_png, png)
        subprocess.run(["dotnet", str(dll), "--capture-bezel", str(png), str(result / ("playing-" + kind + ".png"))],
                       cwd=cwd, check=True, timeout=30)
        if kind == "combat":
            subprocess.run(["dotnet", str(dll), "--game-windows", str(result)], cwd=cwd, check=True, timeout=35)
            assert playing(), "RetroArch ended while presenting the challenge"
        (result / ("bezel-" + kind + ".json")).write_text(json.dumps({
            "playing": True, "core": "nestopia", "source": str(active_png), "sha256": fingerprint(png), "viewport": viewport, "bezelInfo": info
        }, indent=2), encoding="utf-8")
        shutil.copyfile(png, result / ("bezel-" + kind + ".png"))
        print(f"PASS {kind}: running RetroArch selects the Carbon PNG generated by APIExpose", flush=True)
    finally:
        for _ in range(20):
            if emulator.poll() is not None:
                break
            stop_ra(55481)
            time.sleep(.25)
        if emulator.poll() is None:
            subprocess.run(["taskkill", "/pid", str(emulator.pid), "/T", "/F"], capture_output=True)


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
    carbon = os.environ.get("VIEW_THEME") == "carbon"
    if carbon:
        theme = config / "themes/es-theme-carbon"
        if not (theme / "theme.xml").is_file():
            raise FileNotFoundError("Carbon from the official RetroBat distribution is missing")
        shutil.copytree("theme-overlays/es-theme-carbon/nelfeplay", theme / "nelfeplay", dirs_exist_ok=True)
        for old in settings.getroot().findall("./*[@name='ThemeSet']"):
            settings.getroot().remove(old)
        ET.SubElement(settings.getroot(), "string", name="ThemeSet", value="es-theme-carbon")
    settings.write(config / "es_settings.cfg", encoding="utf-8", xml_declaration=True)
    if not carbon:
        (rom.parent / "theme.xml").write_text(THEME, encoding="utf-8")
    plugin = root / "plugins/Bench"
    (plugin / "tools").mkdir(parents=True, exist_ok=True)
    (plugin / "resources").mkdir(exist_ok=True)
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
                                cwd=plugin, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=240)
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
    if carbon:
        prepare_bezel_run(root, bench)
        verify_artwork_setting(root, rom, result, dll, plugin)
        for kind, palette in [("combat", "blue"), ("coop", "gray")]:
            set_colorset(root, palette)
            verify_game_bezel(root, rom, result, dll, plugin, kind)


if __name__ == "__main__":
    main()
