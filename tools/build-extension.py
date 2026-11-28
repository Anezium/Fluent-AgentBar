"""Generate the browser-extension manifest from the plugin catalog.

The extension's ID is pinned by the public key in ext_key_b64.txt (next to this
file), so it stays stable whether loaded unpacked or packed. host_permissions
are the exact cookie domains of the cookie-based providers, so the extension can
read only those sites' cookies. Run after tools/import-codexbar-plugins.py.

Usage: python tools/build-extension.py
"""

from __future__ import annotations

import json
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CATALOG = ROOT / "winui" / "Plugins" / "catalog.json"
EXT_DIR = ROOT / "browser-extension"
KEY_FILE = Path(__file__).resolve().parent / "ext_key_b64.txt"
HOST_NAME = "com.anezium.fluentagentbar"
VERSION = "0.1.0"


def main() -> int:
    catalog = json.loads(CATALOG.read_text(encoding="utf-8"))
    domains: list[str] = []
    for entry in catalog:
        if entry.get("usesCookies"):
            for domain in entry.get("cookieDomains") or []:
                if domain not in domains:
                    domains.append(domain)

    host_permissions = [f"https://{domain}/*" for domain in sorted(domains)]

    manifest = {
        "manifest_version": 3,
        "name": "Fluent AgentBar cookie bridge",
        "version": VERSION,
        "description": "Sends your signed-in cookies for a chosen provider to Fluent AgentBar. Reads only the sites you pick.",
        "key": KEY_FILE.read_text(encoding="utf-8").strip(),
        "minimum_chrome_version": "116",
        "permissions": ["cookies", "nativeMessaging"],
        "host_permissions": host_permissions,
        "action": {"default_popup": "popup.html", "default_title": "Fluent AgentBar cookie bridge"},
    }

    EXT_DIR.mkdir(exist_ok=True)
    (EXT_DIR / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    (EXT_DIR / "host-name.txt").write_text(HOST_NAME + "\n", encoding="utf-8")
    print(f"manifest: {len(host_permissions)} cookie domains, host {HOST_NAME}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
