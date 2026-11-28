# Fluent AgentBar cookie bridge (browser extension)

Sends your signed-in session cookies for one web-session provider (Mistral,
Perplexity, T3 Chat, Notion, Zed, …) to the Fluent AgentBar desktop app, so you
don't have to paste a Cookie header by hand. Windows browsers no longer let
another app read Chromium's encrypted cookies directly, so this extension reads
them with your permission and hands only the provider you pick to the app.

## How it works

- The extension reads cookies **only** for the domains of the provider you click
  (`host_permissions` in `manifest.json`, generated from the app's provider list).
- It talks to the app over **Chrome Native Messaging** — no network port. The
  browser launches the app's registered host, which handles one message and exits.
- The app stores the cookie header in the Windows Credential Manager for that
  provider's profile, exactly as the manual paste does.

## Setup

1. In Fluent AgentBar: **Settings → Browser cookie bridge → Connect**. This
   registers the native messaging host for Chromium-family browsers.
2. In your browser: open the extensions page (e.g. `chrome://extensions`), turn
   on **Developer mode**, choose **Load unpacked**, and pick this folder.
3. Click the extension, sign in to a provider's site, then click **Send**.

## Rebuilding the manifest

`manifest.json` is generated from the plugin catalog:

```
python tools/build-extension.py
```

The extension ID is pinned by the public key in `manifest.json` (`key`), derived
from `tools/ext_signing_key.pem` (kept out of git). The app allow-lists that ID.
