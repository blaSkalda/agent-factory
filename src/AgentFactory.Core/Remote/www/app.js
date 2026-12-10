// Agent Factory remote control: polls the app's state and lets the owner decide approvals from the phone.
// Every value from the server is set with textContent, never as HTML: node titles, logs and handoffs are written by
// agents and may quote foreign text.
"use strict";

const TOKEN_KEY = "agent-factory-token";
const POLL_MS = 3000;
const $ = (id) => document.getElementById(id);

let token = null;
let timer = null;
let lastApprovalId = null;
let busy = false;

function readToken() {
  // The QR code carries the token in the fragment (#t=…), which the browser never sends to a server. Keep it in
  // this browser and drop it from the address bar right away.
  const hash = new URLSearchParams(location.hash.slice(1));
  const fromLink = hash.get("t");
  if (fromLink) {
    try { localStorage.setItem(TOKEN_KEY, fromLink); } catch { /* private mode: keep it for this tab only */ }
    history.replaceState(null, "", location.pathname);
    return fromLink;
  }
  try { return localStorage.getItem(TOKEN_KEY); } catch { return null; }
}

async function api(path, options = {}) {
  const response = await fetch(path, {
    ...options,
    cache: "no-store",
    headers: { ...(options.headers || {}), Authorization: "Bearer " + token },
  });
  if (response.status === 401 || response.status === 429) {
    if (response.status === 401) {
      // A revoked key is forgotten: sending it again on every return to the tab would only end in a lockout (429)
      // for this phone's address (agy code review M-17).
      token = null;
      try { localStorage.removeItem(TOKEN_KEY); } catch { /* private mode */ }
    }
    showPairing(response.status === 429 ? "Příliš mnoho neplatných pokusů, zkus to za minutu." : "Klíč neplatí (v aplikaci byl vytvořen nový). Naskenuj QR kód znovu.");
    throw new Error("unauthorized");
  }
  return response;
}

function showPairing(message) {
  $("main").hidden = true;
  $("pair").hidden = false;
  $("pair-error").hidden = !message;
  $("pair-error").textContent = message || "";
  if (timer) { clearTimeout(timer); timer = null; }
}

function setLive(ok) {
  $("live").className = "live " + (ok ? "on" : "off");
  $("live").title = ok ? "Spojeno s továrnou" : "Továrna neodpovídá";
}

async function poll() {
  timer = null;
  try {
    const response = await api("/api/state");
    if (!response.ok) throw new Error(String(response.status));
    render(await response.json());
    setLive(true);
  } catch (error) {
    if (error.message === "unauthorized") return;
    setLive(false);
  }
  schedule();
}

function schedule() {
  if (timer || document.hidden || !token) return;
  timer = setTimeout(poll, POLL_MS);
}

function render(state) {
  $("pair").hidden = true;
  $("main").hidden = false;
  $("task-name").textContent = state.taskName || "Agent Factory";
  $("repo").textContent = state.repository ? state.repository + " · " + state.appVersion : state.appVersion;
  $("status").textContent = state.status || "";
  $("cost").textContent = state.cost || "";

  const pill = $("run-pill");
  const waiting = !!state.approval;
  pill.className = "pill" + (waiting ? " waiting" : state.isRunning ? " running" : "");
  pill.textContent = waiting ? "čeká na tebe" : state.isRunning ? "běží" : state.isPlanning ? "navrhuje" : "nečinná";
  $("stop").hidden = !state.isRunning;

  renderApproval(state.approval);
  renderNodes(state.nodes || []);
  renderLog(state.log || []);
  document.title = (waiting ? "⏳ " : "") + "Agent Factory";
}

function renderApproval(approval) {
  const box = $("approval");
  if (!approval) {
    box.hidden = true;
    lastApprovalId = null;
    return;
  }
  box.hidden = false;
  if (approval.nodeId !== lastApprovalId) {
    // A new decision: start with an empty note, load the reports, and tell the owner.
    lastApprovalId = approval.nodeId;
    $("note").value = "";
    $("approval-error").hidden = true;
    $("approval-text").textContent = "Načítám…";
    loadHandoff(approval.nodeId, $("approval-text"));
    if (navigator.vibrate) navigator.vibrate([120, 80, 120]);
  }
  $("approval-title").textContent = approval.title;
  $("approval-question").textContent = approval.question;
  $("approve").textContent = approval.approveLabel;
  $("reject").textContent = approval.rejectLabel;
}

function renderNodes(nodes) {
  const list = $("nodes");
  list.replaceChildren(...nodes.map((node) => {
    const li = document.createElement("li");
    li.className = "s-" + node.state + " clickable";
    const dot = document.createElement("span");
    dot.className = "dot";
    const body = document.createElement("div");
    body.className = "body";
    const title = document.createElement("div");
    title.className = "title";
    title.textContent = node.title;
    const sub = document.createElement("div");
    sub.className = "sub";
    sub.textContent = [node.kind, node.tool, node.usage].filter(Boolean).join(" · ");
    body.append(title, sub);
    const stateText = document.createElement("span");
    stateText.className = "state";
    stateText.textContent = node.stateText;
    li.append(dot, body, stateText);
    li.addEventListener("click", () => openHandoff(node));
    return li;
  }));
}

function renderLog(lines) {
  const list = $("log");
  const atBottom = list.scrollHeight - list.scrollTop - list.clientHeight < 40;
  list.replaceChildren(...lines.map((line) => {
    const li = document.createElement("li");
    const time = document.createElement("span");
    time.className = "time";
    time.textContent = line.time;
    const text = document.createElement("span");
    const label = document.createElement("span");
    label.className = "label";
    label.textContent = line.label;
    text.append(label, document.createTextNode(line.text));
    if (line.kind === "error") text.className = "error";
    if (line.kind === "warning") text.className = "warning";
    li.append(time, text);
    return li;
  }));
  if (atBottom) list.scrollTop = list.scrollHeight;
}

// Each load into a target remembers which request it was: a slower answer for a node tapped earlier must not
// overwrite the handoff of the node shown now (agy code review L-17).
const loads = new WeakMap();

async function loadHandoff(nodeId, target) {
  const mine = (loads.get(target) || 0) + 1;
  loads.set(target, mine);
  try {
    const response = await api("/api/handoff/" + encodeURIComponent(nodeId));
    const body = response.ok ? await response.json() : null;
    if (loads.get(target) === mine) target.textContent = body && body.text ? body.text : "Zatím žádná předávka.";
  } catch (error) {
    if (error.message !== "unauthorized" && loads.get(target) === mine) target.textContent = "Předávku se nepodařilo načíst.";
  }
}

function openHandoff(node) {
  $("handoff-title").textContent = node.title;
  $("handoff-text").textContent = "Načítám…";
  $("handoff").showModal();
  loadHandoff(node.id, $("handoff-text"));
}

async function decide(approve) {
  if (busy || !lastApprovalId) return;
  busy = true;
  $("approve").disabled = $("reject").disabled = true;
  $("approval-error").hidden = true;
  try {
    const response = await api("/api/decision", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ nodeId: lastApprovalId, approve, note: $("note").value }),
    });
    if (!response.ok) {
      const body = await response.json().catch(() => ({}));
      $("approval-error").textContent = body.error || "Rozhodnutí se nepodařilo odeslat.";
      $("approval-error").hidden = false;
    }
  } catch (error) {
    if (error.message !== "unauthorized") {
      $("approval-error").textContent = "Továrna neodpovídá; zkus to znovu.";
      $("approval-error").hidden = false;
    }
  } finally {
    busy = false;
    $("approve").disabled = $("reject").disabled = false;
    if (timer) { clearTimeout(timer); timer = null; }
    if (token) poll();
  }
}

async function stop() {
  if (!confirm("Zastavit běžící flow? Rozpracované uzly skončí a běh půjde později navázat.")) return;
  try {
    const response = await api("/api/stop", { method: "POST" });
    if (!response.ok) {
      const body = await response.json().catch(() => ({}));
      alert(body.error || "Flow se nepodařilo zastavit.");
    }
  } catch { /* the next poll shows the state */ }
}

document.addEventListener("DOMContentLoaded", () => {
  $("approve").addEventListener("click", () => decide(true));
  $("reject").addEventListener("click", () => decide(false));
  $("stop").addEventListener("click", stop);
  $("handoff-close").addEventListener("click", () => $("handoff").close());
  document.addEventListener("visibilitychange", () => {
    if (document.hidden) { if (timer) { clearTimeout(timer); timer = null; } } else if (token) poll();
  });
  token = readToken();
  if (token) poll(); else showPairing();
});
