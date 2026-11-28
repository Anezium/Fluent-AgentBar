// Mistral billing usage, included API / Vibe allowances and credits, ported
// from CodexBar's native Swift provider (Sources/CodexBarCore/Providers/Mistral,
// MIT) to the CodexBar plugin format. Uses the admin.mistral.ai web session
// from a pasted Cookie header (it must contain an ory_session_* cookie; a
// csrftoken cookie enables the Vibe fallback).
defineProvider({
  id: "mistral",
  name: "Mistral",
  endpoints: ["https://admin.mistral.ai", "https://console.mistral.ai"],
  settings: [],
  capabilities: ["browser-cookies", "http-status"],
  cookieDomains: ["admin.mistral.ai"],
  async fetchUsage(ctx) {
    const policy = ctx.browser.availability("admin.mistral.ai");
    if (policy === "off") {
      throw ctx.fail.missingCredential(
        "Paste a Cookie header from a request to admin.mistral.ai (it must include an ory_session_* cookie).",
      );
    }
    const cookie = await ctx.browser.cookieHeader("admin.mistral.ai");
    const pairs = cookie
      .split(";")
      .map((part) => part.trim())
      .filter(Boolean)
      .map((part) => {
        const index = part.indexOf("=");
        return index < 0 ? [part, ""] : [part.slice(0, index).trim(), part.slice(index + 1).trim()];
      });
    if (!pairs.some(([name]) => name.startsWith("ory_session_"))) {
      throw ctx.fail.missingCredential(
        "The Mistral Cookie header has no ory_session_* cookie. Copy it from a signed-in admin.mistral.ai request.",
      );
    }
    const csrf = (pairs.find(([name]) => name === "csrftoken") || [])[1] || null;
    const validCsrf = csrf && !/[;,\r\n]/.test(csrf) ? csrf : null;

    const expired = () =>
      ctx.fail.authenticationExpired("Mistral session expired. Sign in at admin.mistral.ai and paste a fresh Cookie header.");
    const isLoginRedirect = (response) => {
      if (response.status < 300 || response.status > 399) return false;
      const location = response.headers.location || "";
      return /^https:\/\/auth\.mistral\.ai\/self-service\/login(\/|\?|$)/i.test(location);
    };
    const check = (response, label) => {
      if (response.status === 200) return;
      if (response.status === 401 || response.status === 403 || isLoginRedirect(response)) throw expired();
      throw ctx.fail.apiFailure(`Mistral ${label} error: HTTP ${response.status}`);
    };
    const adminHeaders = (referer, accept) => {
      const headers = {
        Accept: accept,
        Cookie: cookie,
        Referer: referer,
        Origin: "https://admin.mistral.ai",
      };
      if (validCsrf) headers["X-CSRFTOKEN"] = validCsrf;
      return headers;
    };

    // Billing usage for the current UTC month.
    const now = ctx.date.now();
    const month = now.getUTCMonth() + 1;
    const year = now.getUTCFullYear();
    const usageResponse = await ctx.http.get(
      `https://admin.mistral.ai/api/billing/v2/usage?month=${month}&year=${year}`,
      { headers: adminHeaders("https://admin.mistral.ai/organization/usage", "*/*") },
    );
    check(usageResponse, "billing usage");
    let billing;
    try {
      billing = JSON.parse(usageResponse.bodyText);
    } catch {
      throw ctx.fail.parseFailure("Mistral returned an unreadable billing usage response.");
    }
    if (!billing || typeof billing !== "object") throw ctx.fail.parseFailure("Mistral billing usage is empty.");

    const priceKey = (eventType, metric, group, zone, tier) =>
      JSON.stringify([eventType ?? null, metric, group, zone ?? null, tier ?? null]);
    const prices = new Map();
    for (const price of Array.isArray(billing.prices) ? billing.prices : []) {
      const value = Number(price && price.price);
      if (!price || !price.billing_metric || !price.billing_group || !Number.isFinite(value)) continue;
      prices.set(
        priceKey(price.event_type, price.billing_metric, price.billing_group, price.api_zone, price.service_tier),
        value,
      );
    }
    const costOf = (entry, units) => {
      if (!entry.billing_metric || !entry.billing_group) return 0;
      const exact = prices.get(
        priceKey(entry.event_type, entry.billing_metric, entry.billing_group, entry.api_zone, entry.service_tier),
      );
      const zoneless = prices.get(priceKey(entry.event_type, entry.billing_metric, entry.billing_group, null, null));
      const cost = units * (exact ?? zoneless ?? 0);
      return Number.isFinite(cost) ? cost : 0;
    };
    const int = (value) => (Number.isSafeInteger(value) ? value : 0);
    // [models, counts toward the month's tokens, counts toward daily tokens]
    const categories = [
      [billing.completion?.models, true, true],
      [billing.chat?.models, true, true],
      [billing.vibe_code?.completion?.models, true, true],
      [billing.ocr?.models, false, false],
      [billing.connectors?.models, false, false],
      [billing.audio?.models, false, false],
      [billing.libraries_api?.pages?.models, false, false],
      [billing.libraries_api?.tokens?.models, false, true],
      [billing.fine_tuning?.training, false, false],
      [billing.fine_tuning?.storage, false, false],
    ];
    let totalCost = 0;
    const tokens = { input: 0, output: 0, cached: 0 };
    const days = new Map();
    for (const [models, countsTokens, countsDailyTokens] of categories) {
      if (!models || typeof models !== "object") continue;
      for (const model of Object.values(models)) {
        if (!model || typeof model !== "object") continue;
        for (const lane of ["input", "output", "cached"]) {
          for (const entry of Array.isArray(model[lane]) ? model[lane] : []) {
            if (!entry || typeof entry !== "object") continue;
            const paid = int(entry.value_paid ?? entry.value ?? 0);
            const consumed = int(entry.value ?? entry.value_paid ?? 0);
            if (countsTokens) tokens[lane] += consumed;
            const cost = costOf(entry, paid);
            if (Number.isFinite(totalCost + cost)) totalCost += cost;
            // Daily buckets for the history chart, keyed by the UTC day.
            const day = typeof entry.timestamp === "string" ? entry.timestamp.trim().slice(0, 10) : "";
            if (/^\d{4}-\d{2}-\d{2}$/.test(day)) {
              const bucket = days.get(day) || { input: 0, output: 0, cached: 0, cost: 0 };
              if (countsDailyTokens) bucket[lane] += consumed;
              if (Number.isFinite(bucket.cost + cost)) bucket.cost += cost;
              days.set(day, bucket);
            }
          }
        }
      }
    }
    const currency = (typeof billing.currency === "string" && billing.currency.trim()
      ? billing.currency.trim()
      : "EUR"
    ).toUpperCase();
    const symbol =
      typeof billing.currency_symbol === "string" && billing.currency_symbol.trim()
        ? billing.currency_symbol.trim()
        : currency === "EUR"
          ? "€"
          : `${currency} `;
    const spend = `${symbol}${Math.max(0, totalCost).toFixed(2)}`;
    const compact = (value) => {
      const abs = Math.abs(value);
      if (abs >= 1e9) return `${(value / 1e9).toFixed(1).replace(/\.0$/, "")}B`;
      if (abs >= 1e6) return `${(value / 1e6).toFixed(1).replace(/\.0$/, "")}M`;
      if (abs >= 1e3) return `${(value / 1e3).toFixed(1).replace(/\.0$/, "")}K`;
      return String(value);
    };

    // Best effort: included API / Vibe allowances from the subscription page's
    // React Server Components payload.
    let apiBudget = null;
    let vibeBudget = null;
    try {
      const page = await ctx.http.get("https://admin.mistral.ai/subscription", {
        timeoutSeconds: 4,
        headers: {
          Accept: "text/html",
          "Accept-Language": "en-US,en;q=0.9",
          Cookie: cookie,
          Referer: "https://admin.mistral.ai/subscription",
        },
      });
      if (page.status === 200) {
        let stream = "";
        const pushes = /self\.__next_f\.push\((\[[\s\S]*?\])\)\s*<\/script>/g;
        let match;
        while ((match = pushes.exec(page.bodyText)) !== null) {
          try {
            const chunk = JSON.parse(match[1]);
            if (Array.isArray(chunk) && chunk[0] === 1 && typeof chunk[1] === "string") stream += chunk[1];
          } catch {}
        }
        const budget = (raw) => {
          if (!raw || typeof raw !== "object") return null;
          const used = Number(raw.usage_percentage);
          const limit = Number(raw.initial_budget);
          const code = typeof raw.currency === "string" ? raw.currency.trim().toUpperCase() : "";
          if (!Number.isFinite(used) || used < 0 || !Number.isFinite(limit) || limit <= 0 || !code) return null;
          const resetsAt = typeof raw.reset_at === "string" && Number.isFinite(Date.parse(raw.reset_at))
            ? new Date(Date.parse(raw.reset_at))
            : null;
          return { usedPercent: used, limit, currency: code, resetsAt };
        };
        const found = [];
        const visit = (value) => {
          if (Array.isArray(value)) value.forEach(visit);
          else if (value && typeof value === "object") {
            if (value.budget && typeof value.budget === "object") {
              const api = budget(value.budget.api_budget);
              const vibe = budget(value.budget.vibe_budget);
              if (api || vibe) found.push({ api, vibe });
            }
            Object.values(value).forEach(visit);
          }
        };
        for (const line of stream.split("\n")) {
          const row = line.match(/^[0-9a-fA-F]+:([[{].*)$/);
          if (!row) continue;
          try {
            visit(JSON.parse(row[1]));
          } catch {}
        }
        const unique = [...new Map(found.map((item) => [JSON.stringify(item), item])).values()];
        if (unique.length === 1) {
          apiBudget = unique[0].api;
          vibeBudget = unique[0].vibe;
        }
      }
    } catch (error) {
      ctx.log("Mistral subscription page failed", String(error && error.message));
    }

    // Vibe fallback through the console when the subscription page has none.
    if (!vibeBudget && validCsrf) {
      try {
        const sessionPairs = pairs.filter(([name]) => name.startsWith("ory_session_")).map(([n, v]) => `${n}=${v}`);
        const vibe = await ctx.http.get(
          "https://console.mistral.ai/api-ui/trpc/billing.vibeUsage?batch=1&input=" +
            "%7B%220%22%3A%7B%22json%22%3Anull%2C%22meta%22%3A%7B%22values%22%3A%5B%22undefined%22%5D%2C%22v%22%3A1%7D%7D%7D",
          {
            timeoutSeconds: 4,
            headers: {
              Accept: "*/*",
              Cookie: [`csrftoken=${validCsrf}`, ...sessionPairs].join("; "),
              "X-CSRFToken": validCsrf,
            },
          },
        );
        if (vibe.status === 200) {
          const json = JSON.parse(vibe.bodyText)?.[0]?.result?.data?.json;
          const used = Number(json?.usage_percentage);
          if (Number.isFinite(used) && used >= 0 && used <= 100) {
            const reset = typeof json.reset_at === "string" ? Date.parse(json.reset_at) : NaN;
            vibeBudget = { usedPercent: used, limit: null, currency: null, resetsAt: Number.isFinite(reset) ? new Date(reset) : null };
          }
        }
      } catch (error) {
        ctx.log("Mistral Vibe fallback failed", String(error && error.message));
      }
    }

    // Best effort: credit balance.
    let credits = null;
    let creditsAmount = 0;
    try {
      const response = await ctx.http.get("https://admin.mistral.ai/api/billing/credits", {
        timeoutSeconds: 4,
        headers: adminHeaders("https://admin.mistral.ai/organization/billing", "*/*"),
      });
      if (response.status === 200) {
        const raw = JSON.parse(response.bodyText);
        const wallet = Number(raw.wallet_amount);
        const notes = Number(raw.credit_notes_amount ?? 0);
        const ongoing = Number(raw.ongoing_usage_balance ?? 0);
        const available = wallet + notes - ongoing;
        if ([wallet, notes, ongoing, available].every(Number.isFinite) && typeof raw.currency === "string") {
          credits = ctx.format.currency(available, raw.currency.trim().toUpperCase());
          creditsAmount = available;
        }
      }
    } catch (error) {
      ctx.log("Mistral credits failed", String(error && error.message));
    }

    const amount = (budget) =>
      budget.limit === null
        ? null
        : `${ctx.format.currency((budget.limit * budget.usedPercent) / 100, budget.currency)} / ${ctx.format.currency(budget.limit, budget.currency)}`;
    const result = { dataConfidence: "exact", details: [] };
    if (apiBudget) {
      result.primary = { title: "Included API", usedPercent: Math.min(100, apiBudget.usedPercent), resetsAt: apiBudget.resetsAt };
    }
    if (vibeBudget) {
      result.secondary = { title: "Monthly Plan", usedPercent: Math.min(100, vibeBudget.usedPercent), resetsAt: vibeBudget.resetsAt };
    }
    const allowanceRows = [
      apiBudget && amount(apiBudget) ? { label: "Included API", value: amount(apiBudget) } : null,
      vibeBudget && amount(vibeBudget) ? { label: "Monthly Plan", value: amount(vibeBudget) } : null,
    ].filter(Boolean);
    if (allowanceRows.length) result.details.push({ title: "Allowances", rows: allowanceRows });
    const monthRows = [
      { label: "API spend", value: spend },
      { label: "Input tokens", value: compact(tokens.input) },
      { label: "Output tokens", value: compact(tokens.output) },
    ];
    if (tokens.cached) monthRows.push({ label: "Cached tokens", value: compact(tokens.cached) });
    // A zero credit balance is the normal state on a subscription: not worth a line.
    if (credits && Math.abs(creditsAmount) >= 0.005) monthRows.push({ label: "Credits", value: credits });
    result.details.push({ title: "This month", rows: monthRows });

    if (days.size > 0) {
      result.costUsage = {
        currency,
        historyDays: days.size,
        windowEnd: now.toISOString().slice(0, 10),
        entries: [...days.entries()]
          .sort(([a], [b]) => (a < b ? -1 : 1))
          .map(([date, day]) => ({
            date,
            inputTokens: day.input,
            outputTokens: day.output,
            cachedTokens: day.cached,
            requests: 0,
            cost: Math.max(0, day.cost),
          })),
      };
    }
    return result;
  },
});
