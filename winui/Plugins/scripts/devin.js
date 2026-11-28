// Devin quota usage, ported from CodexBar's native Swift provider
// (Sources/CodexBarCore/Providers/Devin, MIT) to the CodexBar plugin format.
// Windows has no browser localStorage import, so this is CodexBar's manual
// mode: the Bearer token and x-cog-org-id copied from a successful
// /billing/quota/usage request on app.devin.ai.
defineProvider({
  id: "devin",
  name: "Devin",
  endpoints: ["https://app.devin.ai"],
  settings: [
    {
      key: "DEVIN_BEARER_TOKEN",
      title: "Bearer token",
      subtitle: "Authorization header of a billing/quota/usage request",
      type: "secure",
    },
    {
      key: "DEVIN_ORGANIZATION",
      title: "Organization",
      subtitle: "x-cog-org-id (org-… / org_…), slug or org URL",
      type: "plain",
    },
    // Filled by the Fluent AgentBar browser bridge: every organization found
    // in app.devin.ai's localStorage, as [{ slug, id }], best first.
    { key: "DEVIN_ORG_CANDIDATES", title: "Detected organizations", type: "plain" },
  ],
  capabilities: ["http-status"],
  async fetchUsage(ctx) {
    const manualHelp =
      "On app.devin.ai open Usage & Limits, then in DevTools → Network pick a 200 billing/quota/usage request " +
      "and copy its Authorization and x-cog-org-id headers into Settings.";
    let token = (ctx.settings.getSecret("DEVIN_BEARER_TOKEN") || "").trim();
    if (/^authorization:/i.test(token)) token = token.slice("authorization:".length).trim();
    if (/^bearer\s+/i.test(token)) token = token.replace(/^bearer\s+/i, "").trim();
    if (!token) throw ctx.fail.missingCredential(`No Devin Bearer token. ${manualHelp}`);

    const isInternalId = (value) => value.startsWith("org-") || value.startsWith("org_");
    const normalizeOrganization = (raw) => {
      let value = (raw || "").trim();
      if (!value) return null;
      const url = value.match(/^https?:\/\/([^/]+)(\/[^?#]*)?/i);
      if (url && /(^|\.)devin\.ai$/i.test(url[1])) {
        const parts = (url[2] || "").split("/").filter(Boolean);
        if (parts.length >= 2 && parts[0] === "org") value = `org/${parts[1]}`;
        else if (parts.length >= 2 && parts[0] === "organizations") value = `organizations/${parts[1]}`;
      }
      value = value.replace(/^\/+|\/+$/g, "");
      if (value.startsWith("org/") || value.startsWith("organizations/")) return value;
      return isInternalId(value) ? `organizations/${value}` : `org/${value}`;
    };
    // Organizations to try: the one typed in Settings first, then those the
    // browser bridge detected. Each becomes one or more (path, x-cog-org-id)
    // attempts, as CodexBar builds them.
    const candidates = [];
    const manual = normalizeOrganization(ctx.settings.get("DEVIN_ORGANIZATION"));
    if (manual) {
      candidates.push(
        manual.startsWith("organizations/")
          ? { slug: null, id: manual.slice("organizations/".length) }
          : { slug: manual.replace(/^org\//, ""), id: null },
      );
    }
    try {
      for (const found of JSON.parse(ctx.settings.get("DEVIN_ORG_CANDIDATES") || "[]")) {
        const slug = typeof found?.slug === "string" && found.slug.trim() ? found.slug.trim() : null;
        const id = typeof found?.id === "string" && isInternalId(found.id.trim()) ? found.id.trim() : null;
        if (slug || id) candidates.push({ slug, id });
      }
    } catch {}
    if (candidates.length === 0) {
      throw ctx.fail.missingCredential(
        "Set the Devin Organization: the x-cog-org-id header (org-… or org_…) of a successful quota request, " +
          "or send the session again from the Fluent AgentBar browser extension.",
      );
    }

    const attempts = [];
    const seen = new Set();
    const attempt = (path, id) => {
      const key = `${path}|${id || ""}`;
      if (!seen.has(key)) {
        seen.add(key);
        attempts.push({ path, id });
      }
    };
    for (const { slug, id } of candidates) {
      if (id) attempt(`${id}/billing/quota/usage`, id);
      if (slug) {
        if (id) attempt(`org/${slug}/billing/quota/usage`, id);
        attempt(`org/${slug}/billing/quota/usage`, null);
        attempt(`${slug}/billing/quota/usage`, null);
      }
      if (id) attempt(`organizations/${id}/billing/quota/usage`, id);
    }

    const baseHeaders = {
      Accept: "application/json",
      "Accept-Language": "en-US,en;q=0.9",
      "User-Agent":
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36",
      Authorization: `Bearer ${token}`,
    };

    let lastError = null;
    let organizationRejected = false;
    let data = null;
    let organization = null;
    for (const { path, id } of attempts.slice(0, 12)) {
      const headers = id ? { ...baseHeaders, "x-cog-org-id": id } : baseHeaders;
      const response = await ctx.http.get(`https://app.devin.ai/api/${path}`, { headers });
      if (response.status === 200) {
        try {
          data = JSON.parse(response.bodyText);
        } catch {
          throw ctx.fail.parseFailure("Devin returned an unreadable quota response.");
        }
        organization = path.replace(/\/billing\/quota\/usage$/, "");
        break;
      }
      if (response.status === 401 || response.status === 403) {
        let detail = null;
        try {
          detail = JSON.parse(response.bodyText).detail;
        } catch {}
        if (detail === "No organizations found for auth1 user") {
          // This organization is not one the session belongs to: try the next.
          organizationRejected = true;
          continue;
        }
        throw ctx.fail.authenticationExpired(
          `Devin rejected the session token (invalid or expired). ${manualHelp}`,
        );
      }
      lastError = ctx.fail.apiFailure(`Devin API error: HTTP ${response.status}`);
    }
    if (data === null && organizationRejected) {
      throw ctx.fail.missingCredential(
        "Devin did not accept any detected organization. Open the organization's Usage & Limits page on " +
          "app.devin.ai, send the session again from the browser extension, or copy the x-cog-org-id header " +
          "of a successful billing/quota/usage request into Organization.",
      );
    }
    if (data === null) throw lastError || ctx.fail.apiFailure("No Devin quota endpoint succeeded.");

    const number = (value) => {
      if (typeof value === "number" && Number.isFinite(value)) return value;
      if (typeof value === "string" && value.trim() !== "" && Number.isFinite(Number(value))) return Number(value);
      return null;
    };
    const date = (value) => {
      if (typeof value === "string") {
        const parsed = Date.parse(value);
        if (Number.isFinite(parsed)) return new Date(parsed);
        if (number(value) !== null) return date(number(value));
        return null;
      }
      const numeric = number(value);
      if (numeric === null || numeric <= 0) return null;
      return new Date(numeric > 1e10 ? numeric : numeric * 1000);
    };
    const clamp = (value) => Math.min(100, Math.max(0, value));
    const fraction = (value) => (value <= 1 ? value * 100 : value);
    const current = (percent, resetsAt) => {
      const used = number(percent);
      if (used === null) return null;
      return { usedPercent: clamp(used < 1 ? used * 100 : used), resetsAt: date(resetsAt) };
    };
    const percentOf = (value) => {
      const direct = number(value);
      if (direct !== null) return fraction(direct);
      if (!value || typeof value !== "object" || Array.isArray(value)) return null;
      for (const key of ["used_percent", "usedPercent", "usage_percent", "usagePercent", "percent_used", "percentUsed", "percent"]) {
        const found = number(value[key]);
        if (found !== null) return fraction(found);
      }
      for (const key of ["remaining_percent", "remainingPercent", "percent_remaining", "percentRemaining"]) {
        const found = number(value[key]);
        if (found !== null) return 100 - fraction(found);
      }
      const first = (keys) => keys.map((key) => number(value[key])).find((found) => found !== null) ?? null;
      const used = first(["used", "usage", "used_count", "usedCount", "consumed"]);
      const limit = first(["limit", "quota", "total", "max", "available"]);
      if (used !== null && limit !== null && limit > 0) return (used / limit) * 100;
      const remaining = first(["remaining", "left", "available"]);
      if (remaining !== null && limit !== null && limit > 0) return ((limit - remaining) / limit) * 100;
      return null;
    };
    const windowFrom = (value) => {
      const percent = percentOf(value);
      if (percent !== null) {
        let resetsAt = null;
        if (value && typeof value === "object") {
          for (const [key, child] of Object.entries(value)) {
            if (/reset/i.test(key) && date(child)) {
              resetsAt = date(child);
              break;
            }
          }
        }
        return { usedPercent: clamp(percent), resetsAt };
      }
      if (value && typeof value === "object" && !Array.isArray(value)) {
        for (const child of Object.values(value)) {
          const nested = windowFrom(child);
          if (nested) return nested;
        }
      }
      return null;
    };
    const findWindow = (value, matches) => {
      if (Array.isArray(value)) {
        for (const child of value) {
          const found = findWindow(child, matches);
          if (found) return found;
        }
      } else if (value && typeof value === "object") {
        for (const [key, child] of Object.entries(value)) {
          if (matches(key.toLowerCase())) {
            const found = windowFrom(child);
            if (found) return found;
          }
        }
        for (const child of Object.values(value)) {
          const found = findWindow(child, matches);
          if (found) return found;
        }
      }
      return null;
    };
    const findPlan = (value) => {
      if (Array.isArray(value)) {
        for (const child of value) {
          const found = findPlan(child);
          if (found) return found;
        }
      } else if (value && typeof value === "object") {
        for (const key of ["plan_name", "planName", "plan", "tier", "subscription_tier", "subscriptionTier"]) {
          if (typeof value[key] === "string" && value[key].trim()) {
            return value[key]
              .trim()
              .split(/[_-]/)
              .map((part) => part.charAt(0).toUpperCase() + part.slice(1))
              .join(" ");
          }
        }
        for (const child of Object.values(value)) {
          const found = findPlan(child);
          if (found) return found;
        }
      }
      return null;
    };

    const root = data && typeof data === "object" && !Array.isArray(data) ? data : {};
    const isDaily = (key) => !key.includes("hide") && (key.includes("daily") || key.includes("day"));
    const isWeekly = (key) => !key.includes("hide") && (key.includes("weekly") || key.includes("week"));
    const daily =
      root.hide_daily_quota === true
        ? null
        : current(root.daily_percentage, root.daily_reset_at) || findWindow(data, isDaily);
    const weekly = current(root.weekly_percentage, root.weekly_reset_at) || findWindow(data, isWeekly);
    if (!daily && !weekly) throw ctx.fail.parseFailure("Could not parse Devin usage: missing quota windows.");

    let overage = number(root.overage_balance);
    if (overage === null && number(root.overage_balance_cents) !== null) overage = number(root.overage_balance_cents) / 100;
    if (overage !== null && overage < 0) overage = null;

    const displayOrg = organization.replace(/^org\//, "").replace(/^organizations\//, "");
    const result = {
      // An internal org ID ("org-7340f…") means nothing to a person: only a slug is shown.
      identity: { loginMethod: findPlan(data), organization: isInternalId(displayOrg) ? null : displayOrg },
      dataConfidence: "exact",
    };
    if (daily) result.primary = { title: "Daily", windowMinutes: 1440, ...daily };
    if (weekly) result.secondary = { title: "Weekly", windowMinutes: 10080, ...weekly };
    if (overage !== null && overage >= 0.005) {
      result.details = [{ title: "Extra usage", rows: [{ label: "Balance", value: ctx.format.usd(overage) }] }];
    }
    return result;
  },
});
