const hostName = 'com.desktopcanvas.zoom';
const automaticPerTab = { mode: 'automatic', scope: 'per-tab' };

export function inverseZoom(base, scale) {
    return base / scale;
}

export function createZoomLink(api) {
    let linked;
    let pending = Promise.resolve();

    // Serialize Chrome writes, including restoration and connection changes.
    const enqueue = work => {
        pending = pending.then(work).catch(error => console.warn('DCA zoom:', error.message));
        return pending;
    };

    const owns = (session, generation) =>
        linked === session && session.generation === generation && !session.loading;

    async function badge(id, text, title) {
        try {
            await api.action.setBadgeText({ tabId: id, text });
            await api.action.setTitle({ tabId: id, title });
        } catch {
            // The tab may have closed during the operation.
        }
    }

    async function restore(session) {
        const original = session.original;
        const generation = session.generation;
        if (!original?.managed || !owns(session, generation))
            return;
        // Chrome resets per-tab settings during navigation. Never write zoom
        // into per-origin settings, even if a navigation raced disconnection.
        const current = await api.tabs.getZoomSettings(session.id);
        if (!owns(session, generation) || current.mode !== 'automatic' || current.scope !== 'per-tab')
            return;
        try {
            await api.tabs.setZoom(session.id, original.factor);
        } finally {
            if (owns(session, generation))
                await api.tabs.setZoomSettings(session.id, original.settings);
        }
    }

    async function stop(session, text = '', title = 'このタブの連動はオフです。') {
        if (linked !== session)
            return;
        try {
            await restore(session);
        } catch (error) {
            text = 'ERR';
            title = '元の倍率を復元できませんでした。' + error.message;
            console.warn('DCA zoom restore:', error.message);
        } finally {
            linked = undefined;
            session.port?.disconnect();
            await badge(session.id, text, title);
        }
    }

    async function adjust(session) {
        const generation = session.generation;
        if (!owns(session, generation) || session.scale === undefined)
            return;
        if (!session.original) {
            const settings = await api.tabs.getZoomSettings(session.id);
            const factor = await api.tabs.getZoom(session.id);
            if (!owns(session, generation))
                return;
            if (settings.mode !== 'automatic' || !Number.isFinite(factor) || factor <= 0)
                throw new Error('このタブの表示倍率には連動できません。');
            session.original = { factor, settings: { mode: settings.mode, scope: settings.scope }, managed: false };
        }
        if (!session.original.managed) {
            await api.tabs.setZoomSettings(session.id, automaticPerTab);
            if (!owns(session, generation))
                return;
            session.original.managed = true;
        }
        const scale = session.scale;
        const factor = inverseZoom(session.original.factor, scale);
        if (factor !== session.applied) {
            const current = await api.tabs.getZoomSettings(session.id);
            if (!owns(session, generation))
                return;
            if (current.mode !== 'automatic' || current.scope !== 'per-tab')
                throw new Error('Chromeでタブ単位のズームを設定できません。');
            await api.tabs.setZoom(session.id, factor);
            if (!owns(session, generation))
                return;
            session.applied = factor;
        }
        const actual = await api.tabs.getZoom(session.id);
        if (owns(session, generation))
            await badge(session.id, 'ON', `連動中。DCA ${Math.round(scale * 100)}% ／ ページ ${Math.round(actual * 100)}%`);
    }

    function schedule(session) {
        if (session.scheduled)
            return;
        session.scheduled = true;
        enqueue(async () => {
            session.scheduled = false;
            try {
                await adjust(session);
            } catch (error) {
                await stop(session, 'ERR', 'Chromeが倍率を適用できませんでした。' + error.message);
                console.warn('DCA zoom update:', error.message);
            }
        });
    }

    return {
        toggle(tab) {
            return enqueue(async () => {
                if (!Number.isInteger(tab.id))
                    return;
                const sameTab = linked?.id === tab.id;
                if (linked)
                    await stop(linked);
                if (sameTab)
                    return;
                const session = { id: tab.id, generation: 0, loading: tab.status === 'loading' };
                linked = session;
                await badge(tab.id, '...', 'DCAへの接続待ち');
                if (linked !== session)
                    return;
                try {
                    session.port = api.runtime.connectNative(hostName);
                    session.port.onMessage.addListener(message => {
                        const scale = message?.scale;
                        if (linked !== session || !Number.isFinite(scale) || scale < .5 || scale > 2)
                            return;
                        session.scale = scale;
                        schedule(session);
                    });
                    session.port.onDisconnect.addListener(() => {
                        const error = api.runtime.lastError?.message;
                        enqueue(() => {
                            if (error)
                                return stop(session, 'ERR', 'DCAとの接続が切れました。' + error);
                            if (session.scale === undefined)
                                return stop(session, 'ERR', 'DCAの倍率を受信できません。DCAを起動し、ChromeをAoDに選んでください。');
                            return stop(session, '', 'DCAとの接続が終了しました。');
                        });
                    });
                } catch (error) {
                    await stop(session, 'ERR', 'DCAへの接続を開始できませんでした。' + error.message);
                }
            });
        },

        navigation(id, status) {
            if (linked?.id !== id)
                return;
            if (status === 'loading') {
                linked.generation++;
                linked.loading = true;
                linked.original = undefined;
                linked.applied = undefined;
            } else if (status === 'complete' && linked.loading) {
                linked.loading = false;
                schedule(linked);
            }
        },

        removed(id) {
            if (linked?.id === id) {
                const session = linked;
                linked = undefined;
                session.port?.disconnect();
            }
        },

        detach(id) {
            return enqueue(() => linked?.id === id ? stop(linked) : undefined);
        },

        idle: () => pending,
    };
}
