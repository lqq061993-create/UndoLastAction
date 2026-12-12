const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const ts = require("typescript");

const source = fs.readFileSync(path.resolve(__dirname, "../src/mods/undo-ui.tsx"), "utf8");
const { outputText } = ts.transpileModule(source, {
    fileName: "undo-ui.tsx",
    compilerOptions: { jsx: ts.JsxEmit.ReactJSX, module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2020 },
});
const ui = {};
new Function("exports", "require", outputText)(ui, () => ({}));
const summary = (verification) => ui.formatUndoFinishedSummary({
    verification, finishedNotice: "RestoreReview", finishedTotalCount: 3, finishedRestoredCount: 2,
    finishedSkippedCount: 1, finishedNotCaptured: 0,
}, (_, fallback) => fallback);

test("distinguishes a submitted request from a route with an unconfirmed third stop", () => {
    const message = summary("1|1|0|0|stop|62000|3");
    assert.match(message, /Submitted 2 \/ 3.*Matched 1.*Unconfirmed 1.*Route #62000 · stop 3.*Skipped: 1/);
});
test("identifies the building with missing access and reports omitted stops separately", () => {
    assert.match(summary("0|1|0|0|entrance|61001|0"), /Building #61001 · road entrance/);
    assert.match(summary("1|0|0|1|stop|94|2"), /Skipped stops 1.*Route #94 · stop 2/);
});

test("disabled checks keep the submission and skip counts without a review summary", () => {
    assert.equal(summary(""), "Submitted 2 / 3 · Skipped: 1");
});
