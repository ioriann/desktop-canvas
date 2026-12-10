import { createZoomLink } from './zoom-link.mjs';

const link = createZoomLink(chrome);
chrome.runtime.onMessage.addListener((message, sender, respond) => {
    if (sender.url !== chrome.runtime.getURL('popup.html') ||
        message?.type !== 'toggleZoom' || !Number.isInteger(message.tabId))
        return;
    chrome.tabs.get(message.tabId)
        .then(tab => link.toggle(tab))
        .then(() => respond({ ok: true }), error => respond({ error: error.message }));
    return true;
});
chrome.tabs.onUpdated.addListener((id, change) => link.navigation(id, change.status));
chrome.tabs.onRemoved.addListener(id => link.removed(id));
chrome.tabs.onDetached.addListener(id => { void link.detach(id); });
