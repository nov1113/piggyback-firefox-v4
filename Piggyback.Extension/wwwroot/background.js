// Captures traffic from selected tabs and stores it in IndexedDB.
const MAX_BYTES = 5 * 1024 * 1024;
const FILTER = { urls: ["<all_urls>"], types: ["main_frame", "sub_frame", "xmlhttprequest"] };
const selected = new Set();
const pending = new Map(); // requestId -> state

// ---- IndexedDB ----
const database = new Promise((resolve, reject) => {
  const open = indexedDB.open("piggyback", 1);
  open.onupgradeneeded = () => open.result.createObjectStore("records", { keyPath: "id", autoIncrement: true });
  open.onsuccess = () => resolve(open.result);
  open.onerror = () => reject(open.error);
});

async function db(mode, action) {
  const tx = (await database).transaction("records", mode);
  const request = action(tx.objectStore("records"));
  return new Promise((resolve, reject) => {
    tx.oncomplete = () => resolve(request.result);
    tx.onerror = tx.onabort = () => reject(tx.error);
  });
}

// A separate lookup made after the request: it may differ from the one the request used.
async function lookup(url) {
  let timer;
  try {
    const host = new URL(url).hostname.replace(/^\[|\]$/g, "");
    const answer = await Promise.race([
      browser.dns.resolve(host, ["canonical_name"]),
      new Promise((_, reject) => { timer = setTimeout(() => reject(new Error("lookup timed out")), 5000); })
    ]);
    return { host, addresses: answer.addresses, canonicalName: answer.canonicalName || null, isTrr: answer.isTRR ?? null, error: null };
  } catch (e) {
    return { host: null, addresses: [], canonicalName: null, isTrr: null, error: e.message || String(e) };
  } finally {
    clearTimeout(timer);
  }
}

async function save(record) {
  try {
    record.dns = await lookup(record.url);
    await db("readwrite", (s) => s.add(record));
  } catch (e) {
    console.error("Save failed", e);
  }
}

// What the browser reports about the connection actually used.
function network(record, d) {
  record.serverIp = d.ip || record.serverIp;
  record.fromCache = !!d.fromCache;
  const proxy = d.proxyInfo;
  record.proxy = proxy && proxy.type !== "direct" ? `${proxy.type} ${proxy.host}:${proxy.port}` : null;
}

// Reads one record at a time so large bodies are not all held for the list.
async function summaries() {
  const rows = [];
  const tx = (await database).transaction("records", "readonly");
  const cursor = tx.objectStore("records").openCursor(null, "prev");
  return new Promise((resolve, reject) => {
    cursor.onsuccess = () => {
      const c = cursor.result;
      if (!c) return resolve(rows);
      const { id, tabId, type, method, url, status, durationMs, complete, error } = c.value;
      rows.push({ id, tabId, type, method, url, status, durationMs, complete, error });
      c.continue();
    };
    cursor.onerror = () => reject(cursor.error);
  });
}

// ---- Body encoding ----
function encode(chunks, size) {
  if (size === 0) return null;
  const kept = chunks.reduce((n, c) => n + c.length, 0);
  const bytes = new Uint8Array(kept);
  let offset = 0;
  for (const c of chunks) { bytes.set(c, offset); offset += c.length; }
  const truncated = size > kept;

  if (!bytes.includes(0)) {
    const decoder = new TextDecoder("utf-8", { fatal: true });
    // A cut may split a character, so allow dropping up to 3 bytes.
    for (let drop = 0; drop <= (truncated ? 3 : 0); drop++) {
      try {
        return { encoding: "utf8", content: decoder.decode(bytes.subarray(0, kept - drop)), size, truncated };
      } catch { /* try a shorter slice */ }
    }
  }
  let binary = "";
  for (let i = 0; i < bytes.length; i += 0x8000) binary += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  return { encoding: "base64", content: btoa(binary), size, truncated };
}

function collector() {
  const chunks = [];
  let kept = 0, size = 0;
  return {
    add(buffer) {
      const data = new Uint8Array(buffer);
      size += data.length;
      const part = data.slice(0, Math.max(0, MAX_BYTES - kept));
      if (part.length) { chunks.push(part); kept += part.length; }
    },
    body: () => encode(chunks, size)
  };
}

function requestBody(body) {
  if (!body) return null;
  if (body.formData) {
    const content = JSON.stringify(body.formData);
    return { encoding: "form", content: content.slice(0, MAX_BYTES), size: content.length, truncated: content.length > MAX_BYTES };
  }
  const parts = collector();
  let skippedFile = false;
  for (const part of body.raw || []) {
    if (part.bytes) parts.add(part.bytes);
    else skippedFile = true; // uploaded file contents are not provided here
  }
  const result = parts.body();
  if (result && skippedFile) result.truncated = true;
  return result;
}

const headers = (list) => (list || []).map((h) => ({ name: h.name, value: h.value ?? "(binary)" }));

// ---- Capture ----
function newRecord(d) {
  return {
    tabId: d.tabId, type: d.type, method: d.method, url: d.url,
    startedAt: new Date(d.timeStamp).toISOString(),
    requestHeaders: [], requestBody: requestBody(d.requestBody),
    status: null, responseHeaders: [], responseBody: null,
    timeToHeadersMs: null, durationMs: null, complete: false, error: null, redirectUrl: null,
    serverIp: null, fromCache: false, proxy: null, dns: null
  };
}

function finish(id) {
  const state = pending.get(id);
  if (!state) return;
  pending.delete(id);
  clearTimeout(state.timer);
  const record = state.record;
  record.responseBody = state.response.body();
  record.complete = state.networkDone && state.bodyDone && !record.error;
  save(record);
}

function maybeFinish(id) {
  const state = pending.get(id);
  if (state && state.networkDone && state.bodyDone) finish(id);
}

function attachFilter(id, state) {
  let filter;
  try {
    filter = browser.webRequest.filterResponseData(id);
  } catch (e) {
    state.record.error = "Body not readable: " + e.message;
    state.bodyDone = true;
    return;
  }
  filter.ondata = (event) => {
    filter.write(event.data); // pass to the page first, never alter it
    state.response.add(event.data);
  };
  filter.onstop = () => {
    filter.close();
    state.bodyDone = true;
    maybeFinish(id);
  };
  filter.onerror = () => {
    state.record.error = state.record.error || "Body filter: " + filter.error;
    state.bodyDone = true;
    maybeFinish(id);
  };
}

browser.webRequest.onBeforeRequest.addListener((d) => {
  const existing = pending.get(d.requestId);
  if (existing) { // next hop of a redirect: same filter, new record
    existing.record = newRecord(d);
    existing.start = d.timeStamp;
    return {};
  }
  if (!selected.has(d.tabId)) return {};

  const state = { record: newRecord(d), start: d.timeStamp, response: collector(), networkDone: false, bodyDone: false, timer: null };
  pending.set(d.requestId, state);
  attachFilter(d.requestId, state);
  return {};
}, FILTER, ["blocking", "requestBody"]);

browser.webRequest.onSendHeaders.addListener((d) => {
  const state = pending.get(d.requestId);
  if (state) state.record.requestHeaders = headers(d.requestHeaders);
}, FILTER, ["requestHeaders"]);

browser.webRequest.onHeadersReceived.addListener((d) => {
  const state = pending.get(d.requestId);
  if (!state) return;
  state.record.status = d.statusCode;
  state.record.responseHeaders = headers(d.responseHeaders);
  state.record.timeToHeadersMs = d.timeStamp - state.start;
}, FILTER, ["responseHeaders"]);

browser.webRequest.onBeforeRedirect.addListener((d) => {
  const state = pending.get(d.requestId);
  if (!state) return;
  network(state.record, d);
  Object.assign(state.record, {
    status: d.statusCode, redirectUrl: d.redirectUrl, durationMs: d.timeStamp - state.start, complete: true
  });
  save(state.record);
}, FILTER);

function networkEnd(d, error) {
  const state = pending.get(d.requestId);
  if (!state) return;
  state.networkDone = true;
  network(state.record, d);
  state.record.durationMs = d.timeStamp - state.start;
  if (error) state.record.error = error;
  // Save even if the body filter never reports back.
  state.timer = setTimeout(() => finish(d.requestId), error ? 1000 : 30000);
  maybeFinish(d.requestId);
}

browser.webRequest.onCompleted.addListener((d) => networkEnd(d, null), FILTER);
browser.webRequest.onErrorOccurred.addListener((d) => networkEnd(d, d.error), FILTER);

// ---- Re-send a captured request with a different user id ----
// The browser sets these itself.
const OWN_HEADERS = /^(cookie|host|origin|referer|user-agent|content-length|connection|accept-encoding|te|if-.*|sec-.*)$/i;

async function replay(id, url, body) {
  const fail = (error) => ({ status: null, url, body: null, error });
  try {
    const record = await db("readonly", (s) => s.get(id));
    if (!record) return fail("That entry no longer exists.");
    // The captured headers may hold a token, so never send them to another site.
    if (new URL(url).origin !== new URL(record.url).origin) return fail("The URL must stay on the same site.");

    const copy = {};
    for (const h of record.requestHeaders) if (!OWN_HEADERS.test(h.name)) copy[h.name] = h.value;
    const options = { method: record.method, headers: copy, credentials: "include", cache: "no-store", redirect: "follow" };
    if (record.method !== "GET" && record.method !== "HEAD" && record.requestBody) {
      const type = record.requestHeaders.find((h) => h.name.toLowerCase() === "content-type")?.value || "";
      if (record.requestBody.truncated || record.requestBody.encoding === "base64" || /multipart/i.test(type))
        return fail("This body type cannot be re-sent (file upload, binary or cut off).");
      options.body = body;
    }
    const response = await fetch(url, options);
    const text = await response.text();
    return { status: response.status, url: response.url, body: text.slice(0, MAX_BYTES), error: null };
  } catch (e) {
    return fail(e.message);
  }
}

// ---- Messages from the Piggyback page ----
browser.tabs.onRemoved.addListener((tabId) => selected.delete(tabId));

browser.runtime.onMessage.addListener((message, sender) => {
  // Only our own pages may read or control the log.
  if (sender.id !== browser.runtime.id) return;
  switch (message.type) {
    case "tabs":
      return browser.tabs.query({}).then((tabs) => tabs
        .filter((t) => !t.incognito && !t.url.startsWith(browser.runtime.getURL("")))
        .map((t) => ({ id: t.id, title: t.title || "", url: t.url || "", selected: selected.has(t.id) })));
    case "select":
      if (message.selected) selected.add(message.tabId); else selected.delete(message.tabId);
      return Promise.resolve();
    case "replay": return replay(message.id, message.url, message.body);
    case "list": return summaries();
    case "get": return db("readonly", (s) => s.get(message.id)).then((r) => r || null);
    case "all": return db("readonly", (s) => s.getAll());
    case "clear": return db("readwrite", (s) => s.clear()).then(() => {});
  }
});

browser.browserAction.onClicked.addListener(() => browser.tabs.create({ url: browser.runtime.getURL("index.html") }));
