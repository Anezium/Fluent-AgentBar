"use strict";

// Talks to the Fluent AgentBar app over Chrome Native Messaging. Each call
// launches the app's native-host mode, which handles one message and exits.
const HOST = "com.anezium.fluentagentbar";

const listEl = document.getElementById("list");
const statusEl = document.getElementById("status");

function send(message) {
  return new Promise((resolve, reject) => {
    chrome.runtime.sendNativeMessage(HOST, message, (response) => {
      const error = chrome.runtime.lastError;
      if (error) {
        reject(new Error(error.message));
      } else if (response && response.type === "error") {
        reject(new Error(response.message));
      } else {
        resolve(response);
      }
    });
  });
}

// The exact Cookie header the browser would send to each of the provider's
// declared domains, httpOnly cookies included (that is why an extension is
// needed). Only the chosen provider's sites are read.
async function cookieHeaderFor(domains) {
  const pairs = new Map();
  for (const domain of domains) {
    const cookies = await chrome.cookies.getAll({ url: `https://${domain}/` });
    for (const cookie of cookies) {
      if (!pairs.has(cookie.name)) {
        pairs.set(cookie.name, cookie.value);
      }
    }
  }
  return [...pairs.entries()].map(([name, value]) => `${name}=${value}`).join("; ");
}

function setStatus(text, className) {
  statusEl.textContent = text;
  statusEl.className = className || "";
}

function render(providers) {
  listEl.textContent = "";
  for (const provider of providers) {
    const row = document.createElement("div");
    row.className = "row";

    const name = document.createElement("div");
    name.className = "name";
    name.textContent = provider.name;
    const sub = document.createElement("small");
    sub.textContent = provider.domains.join(", ");
    name.appendChild(sub);

    const button = document.createElement("button");
    button.textContent = "Send";
    button.addEventListener("click", () => sendProvider(provider, button));

    row.appendChild(name);
    row.appendChild(button);
    listEl.appendChild(row);
  }
}

async function sendProvider(provider, button) {
  button.disabled = true;
  button.textContent = "…";
  try {
    const header = await cookieHeaderFor(provider.domains);
    if (!header) {
      throw new Error(`No cookies for ${provider.domains.join(", ")}. Sign in there first.`);
    }
    const response = await send({ type: "cookies", provider: provider.id, header });
    const count = response && response.profiles ? response.profiles : 1;
    button.textContent = "Sent ✓";
    setStatus(`${provider.name}: saved to ${count} profile${count === 1 ? "" : "s"}. Fluent AgentBar will refresh.`, "ok");
  } catch (error) {
    button.disabled = false;
    button.textContent = "Send";
    setStatus(error.message, "err");
  }
}

async function load() {
  try {
    const response = await send({ type: "hello" });
    const providers = (response && response.providers) || [];
    if (providers.length === 0) {
      setStatus("No cookie-based provider profiles yet. Add one in Fluent AgentBar, then reopen this.", "");
      return;
    }
    render(providers);
    setStatus("Sign in to a provider's site, then click Send.", "");
  } catch (error) {
    const hint = /not found|not be found|forbidden|not registered/i.test(error.message)
      ? "Open Fluent AgentBar → Settings → Browser cookie bridge → Connect, then reopen this."
      : error.message;
    setStatus(hint, "err");
  }
}

load();
