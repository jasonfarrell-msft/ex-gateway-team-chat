const form = document.querySelector("#conversation-form");
const identity = document.querySelector("#identity");
const model = document.querySelector("#model");
const start = document.querySelector("#start");
const cancel = document.querySelector("#cancel");
const status = document.querySelector("#status");
const error = document.querySelector("#error");
const signin = document.querySelector("#signin");
const empty = document.querySelector("#empty");
const messages = document.querySelector("#messages");
const count = document.querySelector("#turn-count");
const activity = document.querySelector("#activity");
const localOption = document.querySelector("#local-option");
const runLocally = document.querySelector("#run-locally");
const identityGroup = document.querySelector("#identity-group");
const permissionHelp = document.querySelector("#permission-help");
const localHelp = document.querySelector("#local-help");
let controller;
let configured = false;
let localAvailable = false;

function showError(message, authentication = false) {
  error.textContent = message;
  error.hidden = false;
  signin.hidden = !authentication;
  error.focus();
}

function busy(value) {
  start.disabled = value || !configured;
  identity.disabled = value || !configured || runLocally.checked;
  identity.required = !runLocally.checked;
  runLocally.disabled = value || !configured || !localAvailable;
  model.disabled = value || !configured;
  cancel.hidden = !value;
  activity.hidden = !value;
  form.setAttribute("aria-busy", String(value));
}

async function readJson(response) {
  const contentType = response.headers.get("content-type") ?? "";
  if (!contentType.includes("application/json") && !contentType.includes("application/problem+json")) return null;
  try {
    return await response.json();
  } catch (failure) {
    if (failure instanceof SyntaxError) return null;
    throw failure;
  }
}

function responseError(response, body, local = false) {
  const code = body?.error?.code ?? body?.code;
  if (response.status === 403 && code === "gateway_forbidden") {
    const turns = Number.isInteger(body.completedTurns) ? body.completedTurns : "unknown";
    return local
      ? `AI Gateway access denied (HTTP 403).\nThe current Azure CLI account cannot access this model. Completed replies: ${turns}. Your account needs its own gateway model permission; no managed identity was used.`
      : `AI Gateway access denied (HTTP 403).\nThe selected managed identity cannot access this model. Completed replies: ${turns}. Try its permitted model, or select a different identity.`;
  }
  if (response.status === 401 && code === "gateway_unauthorized") {
    return local
      ? "AI Gateway rejected the local Azure CLI credential (HTTP 401). No managed identity was used."
      : "AI Gateway rejected the backend managed identity (HTTP 401). This is not a user sign-in failure.";
  }
  if (code === "local_execution_forbidden") return "Local execution is not available on this server. Reload the page and use its managed identity options.";
  if (code === "local_identity_unavailable") return "The server's local Azure CLI account is unavailable. Sign in with az login in that environment, then try again. No managed identity fallback was made.";
  if (response.status === 401 || response.status === 403 && code !== "invalid_origin") {
    signin.hidden = false;
    return `App access denied (HTTP ${response.status}). Your sign-in may have expired, or your account/client is not authorized. Sign in with an account in team-chat-users. This is not a confirmed gateway model denial.`;
  }
  if (response.status === 429) return "Too many conversations or gateway quota reached (HTTP 429). Wait before starting a new run; no automatic retry was made.";
  if (response.status === 504) return "The conversation timed out (HTTP 504). No complete transcript is available; no automatic retry was made.";
  if (code === "invalid_origin") return "The app rejected this request's origin. Reopen this application at its normal HTTPS address.";
  return `The conversation failed (HTTP ${response.status}). ${typeof body?.error?.message === "string" ? body.error.message : "The service did not return a usable response."}`;
}

function fill(select, options) {
  select.replaceChildren(...options.map(({ value, label }) => {
    const option = document.createElement("option");
    option.value = value;
    option.textContent = label;
    return option;
  }));
}

function updateMode() {
  const local = localAvailable && runLocally.checked;
  runLocally.checked = local;
  identityGroup.hidden = local;
  permissionHelp.hidden = local;
  localHelp.hidden = !local;
  busy(Boolean(controller));
  if (configured && !controller) {
    status.textContent = local
      ? "Ready using the local Azure CLI account. No managed identity ID will be sent."
      : "Ready when you are. Both matching and cross-model selections are available.";
  }
}

function appendMessages(exchange, turn) {
  const items = exchange.map(message => {
    const item = document.createElement("li");
    item.className = `message ${message.role}`;
    const label = document.createElement("span");
    label.className = "role";
    label.textContent = `${message.role === "user" ? "User" : "Assistant"} / exchange ${turn}`;
    const content = document.createElement("p");
    content.textContent = message.content;
    item.append(label, content);
    return item;
  });
  messages.append(...items);
}

async function loadConfiguration() {
  try {
    const response = await fetch("/configuration", { credentials: "same-origin", redirect: "error", signal: AbortSignal.timeout(15000) });
    const body = await readJson(response);
    if (!response.ok) {
      showError(responseError(response, body), response.status === 401 || response.status === 403);
      status.textContent = "Connection options unavailable.";
      return;
    }
    if (!Array.isArray(body?.identities) || body.identities.length === 0 ||
        !body.identities.every(item => typeof item.clientId === "string" && typeof item.label === "string") ||
        !Array.isArray(body.models) || body.models.length === 0 || !body.models.every(item => typeof item === "string")) {
      throw new Error("invalid_configuration");
    }
    fill(identity, body.identities.map(item => ({ value: item.clientId, label: item.label })));
    fill(model, body.models.map(value => ({ value, label: value })));
    localAvailable = body.localExecutionAvailable === true;
    localOption.hidden = !localAvailable;
    runLocally.checked = localAvailable;
    configured = true;
    updateMode();
  } catch (failure) {
    status.textContent = "Connection options unavailable.";
    showError(failure.message === "invalid_configuration"
      ? "The service returned invalid connection options. Contact the app operator."
      : "Could not load connection options: a sign-in redirect, network failure, or timeout may have occurred. Reopen the app or sign in again.", true);
  }
}

cancel.addEventListener("click", () => controller?.abort("user"));
runLocally.addEventListener("change", updateMode);
form.addEventListener("submit", async event => {
  event.preventDefault();
  if (controller || !configured) return;
  controller = new AbortController();
  const request = controller;
  const timeout = setTimeout(() => request.abort("timeout"), 190000);
  const local = localAvailable && runLocally.checked;
  const selectedClientId = local ? null : identity.value;
  const selectedModel = model.value;
  busy(true);
  error.hidden = true;
  signin.hidden = true;
  empty.hidden = true;
  messages.replaceChildren();
  count.textContent = "0 / 10 replies";
  status.textContent = "Connecting to AI Gateway. Waiting for the first reply...";
  let completed = 0;
  let reader;
  try {
    const response = await fetch("/conversations/stream", {
      method: "POST",
      credentials: "same-origin",
      redirect: "error",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(local
        ? { model: selectedModel, runLocally: true }
        : { clientId: selectedClientId, model: selectedModel }),
      signal: request.signal
    });
    if (!response.ok) {
      const body = await readJson(response);
      const message = responseError(response, body, local);
      showError(message, !signin.hidden);
      status.textContent = "Conversation stopped. No complete transcript returned.";
      return;
    }
    if (!response.headers.get("content-type")?.includes("application/x-ndjson") || !response.body) {
      throw new Error("invalid_transcript");
    }
    reader = response.body.getReader();
    const decoder = new TextDecoder("utf-8", { fatal: true });
    let buffer = "";
    let complete = false;
    while (true) {
      const chunk = await reader.read();
      buffer += decoder.decode(chunk.value, { stream: !chunk.done });
      let newline;
      while ((newline = buffer.indexOf("\n")) !== -1) {
        const line = buffer.slice(0, newline);
        buffer = buffer.slice(newline + 1);
        if (complete || line.length > 32768) throw new Error("invalid_transcript");
        let event;
        try {
          event = JSON.parse(line);
        } catch {
          throw new Error("invalid_transcript");
        }
        if (event?.type === "exchange") {
          if (completed >= 10 || event.turn !== completed + 1 || event.clientId !== selectedClientId || event.model !== selectedModel ||
              !Array.isArray(event.messages) || event.messages.length !== 2 ||
              !event.messages.every((message, index) => message.role === (index === 0 ? "user" : "assistant") && typeof message.content === "string" && message.content.trim())) {
            throw new Error("invalid_transcript");
          }
          completed++;
          appendMessages(event.messages, completed);
          count.textContent = `${completed} / 10 replies`;
          status.textContent = completed === 10
            ? "Ten replies received. Confirming completion..."
            : `Reply ${completed} of 10 received. Waiting for the next reply...`;
        } else if (event?.type === "complete" && completed === 10 && event.turns === 10) {
          complete = true;
        } else if (event?.type === "error" && Number.isInteger(event.status) && event.status >= 400 && event.status <= 599 &&
                   event.body?.completedTurns === completed && typeof event.body?.error?.code === "string") {
          const message = responseError({ status: event.status }, event.body, local).replace("(HTTP ", "(stream error status ");
          showError(message, !signin.hidden);
          status.textContent = `Conversation stopped after ${completed} replies. Earlier exchanges remain visible.`;
          await reader.cancel();
          return;
        } else {
          throw new Error("invalid_transcript");
        }
      }
      if (buffer.length > 32768) throw new Error("invalid_transcript");
      if (chunk.done) {
        if (!complete || buffer.length !== 0) throw new Error("invalid_transcript");
        break;
      }
    }
    status.textContent = local
      ? "Complete. Ten exchanges, using the local Azure CLI account and selected model."
      : "Complete. Ten exchanges, using your selected identity and model.";
  } catch (failure) {
    request.abort(request.signal.aborted ? request.signal.reason : "failure");
    status.textContent = `Conversation stopped after ${completed} replies.`;
    if (request.signal.reason === "user" || request.signal.reason === "timeout") {
      showError(request.signal.reason === "user"
        ? "Conversation cancelled. Earlier exchanges remain visible. An in-flight model call may still incur charges."
        : "The browser request timed out. Earlier exchanges remain visible; no automatic retry was made.");
    } else {
      showError(failure.message === "invalid_transcript"
        ? "The service returned an incomplete or invalid transcript. It was not counted as a successful conversation."
        : "The request could not finish: a sign-in redirect or network failure may have occurred. No automatic retry was made. Reopen the app or sign in again.", failure.message !== "invalid_transcript");
    }
  } finally {
    clearTimeout(timeout);
    reader?.releaseLock();
    controller = undefined;
    busy(false);
  }
});

loadConfiguration();
