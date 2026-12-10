import test from 'node:test';
import assert from 'node:assert/strict';
import { createZoomLink, inverseZoom } from '../chrome-zoom-extension/zoom-link.mjs';

const originSettings = { mode: 'automatic', scope: 'per-origin' };

function fixture() {
    const zoom = new Map([[1, 1.25], [2, 1.25]]);
    const settings = new Map([[1, originSettings], [2, originSettings]]);
    const writes = [];
    const badges = new Map();
    const titles = new Map();
    let receive, disconnect;
    const api = {
        action: {
            async setBadgeText({ tabId, text }) { badges.set(tabId, text); },
            async setTitle({ tabId, title }) { titles.set(tabId, title); },
        },
        runtime: {
            connectNative(name) {
                assert.equal(name, 'com.desktopcanvas.zoom');
                return {
                    onMessage: { addListener(fn) { receive = fn; } },
                    onDisconnect: { addListener(fn) { disconnect = fn; } },
                    disconnect() {},
                };
            },
        },
        tabs: {
            async getZoom(id) { return zoom.get(id); },
            async getZoomSettings(id) { return settings.get(id); },
            async setZoom(id, factor) {
                assert.equal(settings.get(id).scope, 'per-tab', 'never write a site-wide zoom');
                zoom.set(id, factor);
                writes.push([id, factor]);
            },
            async setZoomSettings(id, value) { settings.set(id, value); },
        },
    };
    const link = createZoomLink(api);
    return { api, link, zoom, settings, writes, badges, titles,
        scale(value) { receive({ scale: value }); },
        drop() { disconnect(); },
    };
}

test('inverse zoom uses the page baseline and the last valid canvas scale', async () => {
    assert.equal(inverseZoom(1.25, 2), .625);
    const f = fixture();
    await f.link.toggle({ id: 1 });
    f.scale(.5);
    f.scale(1);
    f.scale(2);
    f.scale(0);
    await f.link.idle();
    assert.deepEqual(f.writes, [[1, .625]]);
    assert.equal(f.zoom.get(2), 1.25);
    assert.deepEqual(f.settings.get(2), originSettings);
    f.scale(.5);
    await f.link.idle();
    assert.equal(f.zoom.get(1), 2.5);
    await f.link.toggle({ id: 1 });
    assert.equal(f.zoom.get(1), 1.25);
    assert.deepEqual(f.settings.get(1), originSettings);
});

test('native connection failures keep the browser error and let the tab reconnect', async () => {
    const f = fixture();
    await f.link.toggle({ id: 1 });
    f.api.runtime.lastError = { message: 'Native host has exited.' };
    f.drop();
    delete f.api.runtime.lastError;
    await f.link.idle();
    assert.equal(f.badges.get(1), 'ERR');
    assert.match(f.titles.get(1), /Native host has exited/);

    await f.link.toggle({ id: 1 });
    f.scale(.5);
    await f.link.idle();
    assert.equal(f.badges.get(1), 'ON');
    assert.equal(f.zoom.get(1), 2.5);
});

test('navigation reads the new page baseline and disconnect restores it', async () => {
    const f = fixture();
    await f.link.toggle({ id: 1 });
    f.scale(2);
    await f.link.idle();
    assert.equal(f.zoom.get(1), .625);
    f.link.navigation(1, 'loading');
    f.settings.set(1, originSettings);
    f.zoom.set(1, .8);
    const before = f.writes.length;
    f.scale(.5);
    await f.link.idle();
    assert.equal(f.writes.length, before);
    f.link.navigation(1, 'complete');
    await f.link.idle();
    assert.equal(f.zoom.get(1), 1.6);
    f.drop();
    await f.link.idle();
    assert.equal(f.zoom.get(1), .8);
    assert.deepEqual(f.settings.get(1), originSettings);
});

test('disconnect during navigation does not change the next page', async () => {
    const f = fixture();
    await f.link.toggle({ id: 1 });
    f.scale(2);
    await f.link.idle();
    f.link.navigation(1, 'loading');
    f.settings.set(1, originSettings);
    f.zoom.set(1, .9);
    f.drop();
    f.link.navigation(1, 'complete');
    await f.link.idle();
    assert.equal(f.zoom.get(1), .9);
    assert.deepEqual(f.writes, [[1, .625]]);
});

test('selecting another tab restores the first tab before transferring the link', async () => {
    const f = fixture();
    await f.link.toggle({ id: 1 });
    f.scale(2);
    await f.link.idle();
    await f.link.toggle({ id: 2 });
    f.scale(.5);
    await f.link.idle();
    assert.equal(f.zoom.get(1), 1.25);
    assert.equal(f.zoom.get(2), 2.5);
    await f.link.detach(2);
    assert.equal(f.zoom.get(2), 1.25);
});
