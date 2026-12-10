const status = document.querySelector('#status');
const button = document.querySelector('#toggle');

async function setup() {
    const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
    if (!Number.isInteger(tab?.id))
        throw new Error('対象のタブが見つかりません。');

    const target = { tabId: tab.id };
    let busy = false;
    let commandError;

    async function refresh() {
        if (busy)
            return;
        try {
            const [badge, title] = await Promise.all([
                chrome.action.getBadgeText(target),
                chrome.action.getTitle(target),
            ]);
            if (busy)
                return;
            const linked = badge === 'ON' || badge === '...';
            const idle = !badge && title === 'DCA 反比例ズーム';
            status.textContent = commandError ?? (idle ? 'このタブの連動はオフです。' : title);
            button.textContent = linked ? '連動を解除' : 'このタブを連動';
            button.disabled = false;
        } catch (error) {
            status.textContent = error.message;
            button.disabled = true;
        }
    }

    button.addEventListener('click', async () => {
        busy = true;
        button.disabled = true;
        try {
            const result = await chrome.runtime.sendMessage({ type: 'toggleZoom', tabId: tab.id });
            commandError = result?.error;
        } catch (error) {
            commandError = error.message;
        } finally {
            busy = false;
            await refresh();
        }
    });

    async function watch() {
        await refresh();
        setTimeout(watch, 400);
    }
    await watch();
}

setup().catch(error => { status.textContent = error.message; });
