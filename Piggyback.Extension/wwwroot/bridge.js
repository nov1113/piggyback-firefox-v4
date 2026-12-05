// Thin bridge between the Blazor page and the background script.
const ask = (type, data) => browser.runtime.sendMessage({ type, ...data });

window.piggy = {
  tabs: () => ask("tabs"),
  select: (tabId, selected) => ask("select", { tabId, selected }),
  list: () => ask("list"),
  get: (id) => ask("get", { id }),
  all: () => ask("all"),
  clear: () => ask("clear"),
  replay: (id, url, body) => ask("replay", { id, url, body }),
  download: (name, text) => {
    const link = document.createElement("a");
    link.href = URL.createObjectURL(new Blob([text], { type: "application/json" }));
    link.download = name;
    document.body.appendChild(link);
    link.click();
    link.remove();
    setTimeout(() => URL.revokeObjectURL(link.href), 60000);
  }
};
