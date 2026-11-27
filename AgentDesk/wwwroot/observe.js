"use strict";

const MAX_ENTRIES = 400;
const panes = document.getElementById("panes");
const query = new URLSearchParams(location.search);

function element(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  // textContent only: chat text is untrusted and must never become markup.
  if (text !== undefined) node.textContent = text;
  return node;
}

function label(session) {
  const when = new Date(session.lastWrite).toLocaleString("de-DE", { day: "2-digit", month: "2-digit", hour: "2-digit", minute: "2-digit" });
  const model = (session.model || "?").replace("claude-", "");
  return `${model} · ${when} · ${session.title || session.id.slice(0, 8)}`;
}

function createPane(sessions, initialId, slot) {
  const pane = element("section", "pane");
  const bar = element("div", "bar");
  const select = element("select");
  const state = element("span", "state", "verbinde …");
  const queue = element("div", "queue");
  const feed = element("div", "feed");
  for (const session of sessions) {
    const option = element("option", "", label(session));
    option.value = session.id;
    select.append(option);
  }
  select.value = initialId;
  bar.append(select, state);
  pane.append(bar, queue, feed);
  panes.append(pane);

  let source = null;
  let pending = [];

  function showQueue() {
    queue.textContent = pending.length ? `Warteschlange (${pending.length}):\n${pending.join("\n")}` : "";
  }

  function add(event) {
    const pinned = feed.scrollHeight - feed.scrollTop - feed.clientHeight < 60;
    const isQueue = event.kind === "queue";
    const entry = element("article", `entry ${isQueue ? "queue-entry" : event.kind}`);
    const meta = element("div", "meta");
    const name = isQueue ? `Warteschlange: ${event.operation}` : event.kind === "user" ? "Du" : (event.model || "Assistant").replace("claude-", "");
    meta.append(element("span", "", name));
    if (event.time) meta.append(element("span", "", new Date(event.time).toLocaleTimeString("de-DE")));
    entry.append(meta);
    if (event.text) entry.append(element("div", "body", event.text));
    if (event.tools && event.tools.length) entry.append(element("div", "tools", `→ ${event.tools.join(", ")}`));
    feed.append(entry);
    while (feed.childElementCount > MAX_ENTRIES) feed.firstElementChild.remove();
    if (pinned) feed.scrollTop = feed.scrollHeight;
  }

  function trackQueue(event) {
    if (event.operation === "enqueue") pending.push(event.text || "(ohne Text)");
    else if (event.text && pending.includes(event.text)) pending.splice(pending.indexOf(event.text), 1);
    else pending.shift();
    showQueue();
  }

  function connect(id) {
    if (source) source.close();
    feed.replaceChildren();
    pending = [];
    showQueue();
    state.textContent = "verbinde …";
    state.className = "state";
    source = new EventSource(`/api/observe/stream?session=${encodeURIComponent(id)}`);
    source.onopen = () => { state.textContent = "● live"; state.className = "state live"; };
    source.onerror = () => { state.textContent = "getrennt, versuche erneut …"; state.className = "state lost"; };
    source.addEventListener("entry", (message) => {
      const event = JSON.parse(message.data);
      if (event.kind === "queue") trackQueue(event);
      add(event);
    });
    const params = new URLSearchParams(location.search);
    params.set(slot, id);
    history.replaceState(null, "", `?${params}`);
  }

  select.addEventListener("change", () => connect(select.value));
  connect(initialId);
}

async function start() {
  const response = await fetch("/api/observe/sessions?limit=20");
  if (!response.ok) {
    panes.append(element("p", "", `Chats konnten nicht geladen werden (HTTP ${response.status}). Läuft der Dienst schon in der neuen Version?`));
    return;
  }
  const sessions = await response.json();
  if (!sessions.length) {
    panes.append(element("p", "", "Keine Chats gefunden."));
    return;
  }
  const known = (id) => sessions.some((session) => session.id === id);
  const left = known(query.get("a")) ? query.get("a") : sessions[0].id;
  const right = known(query.get("b")) ? query.get("b") : (sessions[1] || sessions[0]).id;
  createPane(sessions, left, "a");
  createPane(sessions, right, "b");
}

start();
