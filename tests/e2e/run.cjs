const { spawnSync } = require("node:child_process");

const args = process.argv.slice(2);
const testFiles = [];
const env = { ...process.env };
let hasSlowMoFlag = false;

for (let i = 0; i < args.length; i++) {
  const arg = args[i];
  if (arg === "--headed") {
    env.HEADED = "1";
  } else if (arg === "--slow-mo") {
    if (i + 1 >= args.length) {
      console.error("Missing value for --slow-mo.");
      process.exit(1);
    }
    env.SLOW_MO = args[++i];
    hasSlowMoFlag = true;
  } else if (arg.startsWith("--slow-mo=")) {
    env.SLOW_MO = arg.slice("--slow-mo=".length);
    hasSlowMoFlag = true;
  } else {
    testFiles.push(arg);
  }
}

if (testFiles.length === 0) {
  console.error(
    "Usage: node e2e/run.cjs <test-file...> [--headed] [--slow-mo <ms>]",
  );
  process.exit(1);
}

const headedRaw = (env.HEADED || "").trim().toLowerCase();
const isHeaded = headedRaw === "1" || headedRaw === "true";
if (hasSlowMoFlag && !isHeaded) {
  console.error(
    "--slow-mo requires --headed (or HEADED=1). Normal tests always run headless with no slow-mo.",
  );
  process.exit(1);
}

const nodeArgs = isHeaded
  ? ["--test", "--test-concurrency=1", ...testFiles]
  : ["--test", ...testFiles];

const result = spawnSync(process.execPath, nodeArgs, {
  stdio: "inherit",
  env,
});

process.exit(result.status ?? 1);
