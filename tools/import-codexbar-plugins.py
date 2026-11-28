"""Import CodexBar's bundled JavaScript provider plugins into Fluent AgentBar.

Usage: python tools/import-codexbar-plugins.py <path-to-CodexBar-checkout>

Copies Sources/CodexBarCore/Resources/Plugins/*.js (compiled plugins and the
host prelude) into winui/Plugins/, and writes winui/Plugins/catalog.json with
the presentation metadata that CodexBar keeps in its Swift descriptors
(display name, window labels, brand colour, dashboard link) plus a flattened
icon path when the provider SVG is a plain filled-path drawing.

CodexBar is MIT licensed (Copyright (c) 2026 Peter Steinberger); its licence
is copied next to the plugins.
"""

from __future__ import annotations

import json
import re
import shutil
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

SKIP_JS = {"sucrase-3.35.1.min.js"}
PRELUDE = "provider-plugin-prelude.js"

# Providers Fluent AgentBar already implements natively; their plugin
# variants stay out so a provider never appears twice.
NATIVE_IDS = {"codex", "claude", "gemini", "cursor", "grok", "opencodego"}

# Settings CodexBar's Swift descriptors fill before the script runs
# (scriptSettings / *SettingsReader defaults). A value the user enters wins.
# Fluent AgentBar's own ports of CodexBar's Swift-native providers, written in
# the same plugin format (tools/plugins/*.js), with the descriptor metadata the
# Swift side would carry.
LOCAL_PLUGINS = {
    "devin": {"name": "Devin", "sessionLabel": "Daily", "weeklyLabel": "Weekly",
              "dashboardUrl": "https://app.devin.ai", "color": "#317CFF"},
    "mistral": {"name": "Mistral", "sessionLabel": "Included API", "weeklyLabel": "Monthly Plan",
                "dashboardUrl": "https://admin.mistral.ai/organization/usage", "color": "#FF5229"},
}

SETTING_DEFAULTS = {
    "elevenlabs": {"BASE_URL": "https://api.elevenlabs.io/v1/user/subscription"},
    "chutes": {"BASE_URL": "https://api.chutes.ai"},
    "deepgram": {"DEEPGRAM_API_URL": "https://api.deepgram.com/v1"},
    "clawrouter": {"CLAWROUTER_BASE_URL": "https://clawrouter.openclaw.ai"},
    "neuralwatt": {"BASE_URL": "https://api.neuralwatt.com"},
    "moonshot": {"BASE_URL": "https://api.moonshot.ai"},
    "siliconflow": {"SILICONFLOW_BASE_URL": "https://api.siliconflow.com"},
    "nous": {"PORTAL_URL": "https://portal.nousresearch.com"},
}


def swift_specs(core: Path) -> dict[str, dict]:
    specs: dict[str, dict] = {}
    for path in (core / "Providers").rglob("*.swift"):
        text = path.read_text(encoding="utf-8")
        if "PluginProviderSpec(" not in text:
            continue
        body = text[text.index("PluginProviderSpec(") :]
        ident = re.search(r"\bid:\s*\.(\w+)", body)
        if not ident:
            continue

        def string(field: str) -> str | None:
            match = re.search(rf"\b{field}:\s*\"((?:[^\"\\]|\\.)*)\"", body)
            return match.group(1) if match else None

        color = re.search(r"\bcolor:\s*\.init\(hex:\s*0x([0-9A-Fa-f]{6})\)", body)
        specs[ident.group(1).lower()] = {
            "displayName": string("displayName"),
            "sessionLabel": string("sessionLabel"),
            "weeklyLabel": string("weeklyLabel"),
            "opusLabel": string("opusLabel"),
            "dashboardUrl": string("dashboardURL"),
            "color": f"#{color.group(1).upper()}" if color else None,
            "balanceOnly": bool(re.search(r"\bbalanceOnly:\s*true", body)),
        }
    return specs


def plugin_id(source: str) -> str | None:
    match = re.search(r"defineProvider\(\{\s*id:\s*\"([^\"]+)\"", source)
    return match.group(1) if match else None


def cookie_domains(source: str) -> list[str]:
    match = re.search(r"cookieDomains:\s*\[([^\]]*)\]", source)
    if not match:
        return []
    return re.findall(r"[\"']([^\"']+)[\"']", match.group(1))


def plugin_name(source: str) -> str | None:
    match = re.search(r"defineProvider\(\{\s*id:\s*\"[^\"]+\",\s*name:\s*\"([^\"]+)\"", source)
    return match.group(1) if match else None


def icon_path(svg_path: Path) -> dict | None:
    """Return {viewBox, data} for SVGs drawn only with filled <path>s."""
    if not svg_path.exists():
        return None
    try:
        root = ET.fromstring(svg_path.read_text(encoding="utf-8"))
    except ET.ParseError:
        return None
    ns = "{http://www.w3.org/2000/svg}"
    view_box = root.get("viewBox")
    if not view_box:
        width, height = root.get("width"), root.get("height")
        if not width or not height:
            return None
        view_box = f"0 0 {width} {height}"
    datas: list[str] = []
    evenodd = root.get("fill-rule") == "evenodd"
    for element in root.iter():
        tag = element.tag.replace(ns, "")
        if tag in {"svg", "title", "desc", "defs", "g"}:
            if element.get("transform"):
                return None
            continue
        if tag in {"clipPath", "mask", "linearGradient", "radialGradient", "stop"}:
            continue
        if tag != "path":
            return None
        if element.get("transform") or element.get("stroke-width"):
            return None
        if (element.get("fill") or "").lower() == "none":
            return None
        if element.get("fill-rule") == "evenodd":
            evenodd = True
        d = element.get("d")
        if d:
            datas.append(" ".join(d.split()))
    if not datas:
        return None
    data = " ".join(datas)
    if len(data) > 12000:
        return None
    return {"viewBox": view_box, "data": ("F0 " if evenodd else "F1 ") + data}


def main() -> int:
    if len(sys.argv) != 2:
        print(__doc__)
        return 2
    codexbar = Path(sys.argv[1])
    core = codexbar / "Sources" / "CodexBarCore"
    plugins_src = core / "Resources" / "Plugins"
    icons_src = codexbar / "Sources" / "CodexBar" / "Resources"
    out = Path(__file__).resolve().parent.parent / "winui" / "Plugins"
    if out.exists():
        shutil.rmtree(out)
    (out / "scripts").mkdir(parents=True)

    specs = swift_specs(core)
    catalog = []
    for js in sorted(plugins_src.glob("*.js")):
        if js.name in SKIP_JS:
            continue
        source = js.read_text(encoding="utf-8")
        if js.name == PRELUDE:
            shutil.copyfile(js, out / js.name)
            continue
        ident = plugin_id(source)
        if not ident or ident in NATIVE_IDS:
            continue
        # Alternate sources (siliconflow-web.js next to siliconflow.js) share
        # the id; the file named after the id wins.
        if js.stem != ident and (plugins_src / f"{ident}.js").exists():
            continue
        shutil.copyfile(js, out / "scripts" / js.name)
        spec = specs.get(ident.replace("-", "").lower(), {})
        catalog.append(
            {
                "id": ident,
                "script": js.name,
                "name": spec.get("displayName") or plugin_name(source) or ident,
                "sessionLabel": spec.get("sessionLabel"),
                "weeklyLabel": spec.get("weeklyLabel"),
                "opusLabel": spec.get("opusLabel"),
                "dashboardUrl": spec.get("dashboardUrl"),
                "color": spec.get("color"),
                "balanceOnly": spec.get("balanceOnly", False),
                "usesCookies": "browser-cookies" in source,
                "cookieDomains": cookie_domains(source),
                "settingDefaults": SETTING_DEFAULTS.get(ident),
                "icon": icon_path(icons_src / f"ProviderIcon-{ident}.svg"),
            }
        )

    local_dir = Path(__file__).resolve().parent / "plugins"
    for js in sorted(local_dir.glob("*.js")):
        source = js.read_text(encoding="utf-8")
        ident = plugin_id(source)
        meta = LOCAL_PLUGINS.get(ident or "")
        if not ident or meta is None:
            raise SystemExit(f"{js.name}: no LOCAL_PLUGINS entry for id {ident!r}")
        shutil.copyfile(js, out / "scripts" / js.name)
        catalog = [entry for entry in catalog if entry["id"] != ident]
        catalog.append(
            {
                "id": ident,
                "script": js.name,
                "name": meta["name"],
                "sessionLabel": meta.get("sessionLabel"),
                "weeklyLabel": meta.get("weeklyLabel"),
                "opusLabel": None,
                "dashboardUrl": meta.get("dashboardUrl"),
                "color": meta.get("color"),
                "balanceOnly": False,
                "usesCookies": "browser-cookies" in source,
                "cookieDomains": cookie_domains(source),
                "settingDefaults": None,
                "icon": icon_path(icons_src / f"ProviderIcon-{ident}.svg"),
            }
        )

    seen: set[str] = set()
    for entry in catalog:
        if entry["id"] in seen:
            raise SystemExit(f"duplicate plugin id {entry['id']}")
        seen.add(entry["id"])

    (out / "catalog.json").write_text(json.dumps(catalog, indent=1) + "\n", encoding="utf-8")
    shutil.copyfile(codexbar / "LICENSE", out / "CODEXBAR-LICENSE.txt")
    with_icon = sum(1 for entry in catalog if entry["icon"])
    print(f"{len(catalog)} plugins, {with_icon} with icons, "
          f"{sum(1 for e in catalog if e['usesCookies'])} cookie-based -> {out}")
    missing_spec = [e["id"] for e in catalog if e["sessionLabel"] is None]
    if missing_spec:
        print("no Swift descriptor:", " ".join(missing_spec))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
