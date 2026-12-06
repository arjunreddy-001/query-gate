const { chromium } = require("playwright");

function parseSlowMo(raw, fallback) {
  if (raw === undefined || raw === null || String(raw).trim() === "") {
    return fallback;
  }
  const value = Number(raw);
  if (!Number.isFinite(value) || value < 0 || !Number.isInteger(value)) {
    throw new Error(
      `Invalid SLOW_MO value "${raw}". Expected a non-negative integer in milliseconds.`,
    );
  }
  return value;
}

function getLaunchOptions(env = process.env) {
  const headedRaw = (env.HEADED || "").trim().toLowerCase();
  const headed = headedRaw === "1" || headedRaw === "true";

  if (!headed) {
    return { headless: true, slowMo: 0 };
  }

  return {
    headless: false,
    slowMo: parseSlowMo(env.SLOW_MO, 500),
  };
}

async function launchBrowser() {
  return chromium.launch(getLaunchOptions());
}

module.exports = { getLaunchOptions, launchBrowser, parseSlowMo };
