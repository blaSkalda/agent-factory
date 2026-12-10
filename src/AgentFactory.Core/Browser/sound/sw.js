// Agent Factory: the sound switch of the factory's own browser. Every tab is muted unless the user turned the sound on
// in the app; the wish is kept in session storage, so a service worker Chrome restarted after idling keeps it.
"use strict";

async function wantMuted() {
  const { muted } = await chrome.storage.session.get("muted");
  return muted !== false;
}

async function apply() {
  const muted = await wantMuted();
  for (const tab of await chrome.tabs.query({})) {
    if (tab.mutedInfo?.muted !== muted) await chrome.tabs.update(tab.id, { muted });
  }
  return muted;
}

// Called by the app over the DevTools protocol.
self.agentFactorySetMuted = async (value) => {
  await chrome.storage.session.set({ muted: value !== false });
  return apply();
};

chrome.tabs.onCreated.addListener(() => { apply(); });
chrome.tabs.onUpdated.addListener((_id, change) => { if (change.mutedInfo) apply(); });
apply();
