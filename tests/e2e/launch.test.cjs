const test = require("node:test");
const assert = require("node:assert/strict");
const { getLaunchOptions, parseSlowMo } = require("./launch.cjs");

test("getLaunchOptions defaults to headless with no slowMo for normal tests", () => {
  assert.deepEqual(getLaunchOptions({}), { headless: true, slowMo: 0 });
  assert.deepEqual(getLaunchOptions({ SLOW_MO: "500" }), {
    headless: true,
    slowMo: 0,
  });
  assert.deepEqual(getLaunchOptions({ HEADED: "0", SLOW_MO: "500" }), {
    headless: true,
    slowMo: 0,
  });
});

test("getLaunchOptions enables headless: false and defaults slowMo to 500 in headed mode", () => {
  assert.deepEqual(getLaunchOptions({ HEADED: "1" }), {
    headless: false,
    slowMo: 500,
  });
  assert.deepEqual(getLaunchOptions({ HEADED: "true" }), {
    headless: false,
    slowMo: 500,
  });
});

test("getLaunchOptions allows configurable slowMo when headed", () => {
  assert.deepEqual(getLaunchOptions({ HEADED: "1", SLOW_MO: "0" }), {
    headless: false,
    slowMo: 0,
  });
  assert.deepEqual(getLaunchOptions({ HEADED: "1", SLOW_MO: "250" }), {
    headless: false,
    slowMo: 250,
  });
  assert.deepEqual(getLaunchOptions({ HEADED: "1", SLOW_MO: "1200" }), {
    headless: false,
    slowMo: 1200,
  });
});

test("parseSlowMo rejects negative or non-integer values", () => {
  assert.throws(() => parseSlowMo("-1", 500), /Invalid SLOW_MO/);
  assert.throws(() => parseSlowMo("abc", 500), /Invalid SLOW_MO/);
  assert.throws(() => parseSlowMo("12.5", 500), /Invalid SLOW_MO/);
});
