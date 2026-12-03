import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { runInNewContext } from "node:vm";

const source = await readFile(new URL("../src/GatewayChat.Api/wwwroot/app.js", import.meta.url), "utf8");
const markup = await readFile(new URL("../src/GatewayChat.Api/wwwroot/index.html", import.meta.url), "utf8");
const clientId = "ed743ef9-033d-48b6-87b3-e40181f648d5";
const model = "gpt-6-astra-deployment";
const encoder = new TextEncoder();
const tick = () => new Promise(resolve => setImmediate(resolve));
const exchange = turn => ({
  type: "exchange", clientId, model, turn,
  messages: [{ role: "user", content: `Question ${turn}` }, { role: "assistant", content: `Tip ${turn}` }]
});
const line = value => encoder.encode(JSON.stringify(value) + "\n");
const streamResponse = body => new Response(body, { headers: { "Content-Type": "application/x-ndjson" } });

class Element {
  constructor() {
    this.handlers = {};
    this.children = [];
    this.hidden = true;
    this.disabled = true;
    this.value = "";
    this.checked = false;
    this.textContent = "";
  }
  addEventListener(name, handler) { this.handlers[name] = handler; }
  setAttribute() {}
  focus() {}
  append(...items) { this.children.push(...items); }
  replaceChildren(...items) {
    this.children = items;
    this.value = items[0]?.value ?? "";
  }
}

async function harness(respond, localAvailable = false) {
  const elements = new Map();
  const element = selector => {
    assert.notEqual(selector, "#signin", "Frontend must not manage a sign-in control.");
    if (!elements.has(selector)) elements.set(selector, new Element());
    return elements.get(selector);
  };
  let calls = 0;
  runInNewContext(source, {
    document: { querySelector: element, createElement: () => new Element() },
    fetch: async (url, options) => {
      if (url === "/configuration") return Response.json({
        identities: [{ clientId, label: "Astra identity" }], models: [model], localExecutionAvailable: localAvailable
      });
      assert.equal(url, "/conversations/stream");
      assert.deepEqual(JSON.parse(options.body), localAvailable && element("#run-locally").checked
        ? { model, runLocally: true }
        : { clientId, model });
      assert.equal(options.credentials, "same-origin");
      assert.equal(options.redirect, "error");
      calls++;
      return respond(options);
    },
    AbortController, AbortSignal, TextDecoder, setTimeout, clearTimeout
  });
  for (let attempt = 0; element("#start").disabled && attempt < 20; attempt++) await tick();
  assert.equal(element("#start").disabled, false);
  return {
    element,
    submit: () => element("#conversation-form").handlers.submit({ preventDefault() {} }),
    cancel: () => element("#cancel").handlers.click(),
    calls: () => calls
  };
}

test("activity appears before the first reply and exchanges render progressively across UTF-8 chunks", async () => {
  let output;
  const app = await harness(() => streamResponse(new ReadableStream({ start(controller) { output = controller; } })));
  const run = app.submit();
  assert.equal(app.element("#activity").hidden, false);
  assert.equal(app.element("#start").disabled, true);
  assert.match(app.element("#status").textContent, /Waiting for the first reply/);
  const first = exchange(1);
  first.messages[1].content = `${String.fromCodePoint(0x1f955)} <b>literal text</b>`;
  for (const byte of line(first)) output.enqueue(new Uint8Array([byte]));
  for (let attempt = 0; app.element("#messages").children.length === 0 && attempt < 20; attempt++) await tick();
  assert.equal(app.element("#messages").children.length, 2);
  assert.equal(app.element("#messages").children[1].children[1].textContent, first.messages[1].content);
  assert.equal(app.element("#turn-count").textContent, "1 / 10 replies");
  assert.equal(app.element("#activity").hidden, false);
  for (let turn = 2; turn <= 10; turn++) output.enqueue(line(exchange(turn)));
  output.enqueue(line({ type: "complete", turns: 10 }));
  output.close();
  await run;
  assert.equal(app.element("#messages").children.length, 20);
  assert.match(app.element("#status").textContent, /^Complete/);
  assert.equal(app.element("#activity").hidden, true);
});

test("first gateway denial remains distinguishable from application denial", async () => {
  for (const gateway of [true, false]) {
    const app = await harness(() => gateway
      ? Response.json({ error: { code: "gateway_forbidden" }, completedTurns: 0 }, { status: 403 })
      : new Response("", { status: 403 }));
    await app.submit();
    assert.match(app.element("#error").textContent, gateway ? /AI Gateway access denied/ : /App access denied/);
    assert.doesNotMatch(app.element("#error").textContent, /sign.in|team-chat-users/i);
  }
});

test("later gateway denial keeps earlier exchanges and never reports completion", async () => {
  const app = await harness(() => streamResponse(new ReadableStream({
    start(output) {
      output.enqueue(line(exchange(1)));
      output.enqueue(line({ type: "error", status: 403, body: { error: { code: "gateway_forbidden" }, completedTurns: 1 } }));
      output.close();
    }
  })));
  await app.submit();
  assert.equal(app.element("#messages").children.length, 2);
  assert.match(app.element("#error").textContent, /stream error status 403/);
  assert.match(app.element("#status").textContent, /stopped after 1/);
});

test("missing terminal record, malformed order, oversized record and duplicate terminal fail explicitly", async () => {
  const success = [...Array.from({ length: 10 }, (_, index) => exchange(index + 1)), { type: "complete", turns: 10 }];
  const cases = [
    line(exchange(1)),
    line(exchange(2)),
    encoder.encode("x".repeat(32769)),
    encoder.encode(success.concat({ type: "complete", turns: 10 }).map(value => JSON.stringify(value)).join("\n") + "\n")
  ];
  for (const bytes of cases) {
    const app = await harness(() => streamResponse(new ReadableStream({
      start(output) { output.enqueue(bytes); output.close(); }
    })));
    await app.submit();
    assert.match(app.element("#error").textContent, /incomplete or invalid transcript/);
    assert.doesNotMatch(app.element("#status").textContent, /^Complete/);
    assert.equal(app.element("#start").disabled, false);
  }
});

test("duplicate submission does not start another run and cancellation clears activity", async () => {
  const app = await harness(options => streamResponse(new ReadableStream({
    start(output) {
      options.signal.addEventListener("abort", () => output.error(new Error("aborted")));
    }
  })));
  const run = app.submit();
  await tick();
  await app.submit();
  assert.equal(app.calls(), 1);
  app.cancel();
  await run;
  assert.match(app.element("#error").textContent, /cancelled/);
  assert.equal(app.element("#activity").hidden, true);
  assert.equal(app.element("#start").disabled, false);
});

test("local checkbox hides identity and omits clientId; unchecking restores explicit identity mode", async () => {
  const app = await harness(options => {
    const local = JSON.parse(options.body).runLocally === true;
    return streamResponse(new ReadableStream({
      start(output) {
        for (let turn = 1; turn <= 10; turn++) output.enqueue(line({ ...exchange(turn), clientId: local ? null : clientId }));
        output.enqueue(line({ type: "complete", turns: 10 }));
        output.close();
      }
    }));
  }, true);
  assert.equal(app.element("#local-option").hidden, false);
  assert.equal(app.element("#run-locally").checked, true);
  assert.equal(app.element("#identity-group").hidden, true);
  assert.equal(app.element("#identity").disabled, true);
  assert.equal(app.element("#identity").required, false);
  assert.equal(app.element("#local-help").hidden, false);
  await app.submit();
  assert.match(app.element("#status").textContent, /Complete.*Azure CLI/);
  app.element("#run-locally").checked = false;
  app.element("#run-locally").handlers.change();
  assert.equal(app.element("#identity-group").hidden, false);
  assert.equal(app.element("#identity").disabled, false);
  assert.equal(app.element("#identity").required, true);
  await app.submit();
  assert.match(app.element("#status").textContent, /Complete.*selected identity/);
  assert.equal(app.calls(), 2);
});

test("local CLI denial does not imply a managed identity or app sign-in failure", async () => {
  const app = await harness(() =>
    Response.json({ error: { code: "gateway_forbidden" }, completedTurns: 0 }, { status: 403 }), true);
  await app.submit();
  assert.match(app.element("#error").textContent, /current Azure CLI account/);
  assert.match(app.element("#error").textContent, /no managed identity was used/);
  assert.equal(app.element("#run-locally").disabled, false);
});

test("hosted configuration never advertises local checkbox or selects local auth", async () => {
  const app = await harness(() => Response.json({
    error: { code: "gateway_forbidden" }, completedTurns: 0
  }, { status: 403 }));
  assert.equal(app.element("#local-option").hidden, true);
  assert.equal(app.element("#run-locally").disabled, true);
  assert.equal(app.element("#run-locally").checked, false);
  assert.equal(app.element("#identity-group").hidden, false);
  await app.submit();
  assert.match(app.element("#error").textContent, /selected managed identity/);
});

test("frontend has no login/logout controls or client authentication flow", () => {
  assert.doesNotMatch(markup, /\/\.auth\/|id="signin"|class="signout"|Sign in|Sign out/);
  assert.doesNotMatch(source, /\/\.auth\/|signin|signout|team-chat-users/);
});
