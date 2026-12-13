// Please see documentation at https://learn.microsoft.com/aspnet/core/client-side/bundling-and-minification
// for details on configuring this project to bundle and minify static web assets.

(() => {
    const section = document.getElementById("router-watchdog");
    if (!section || !section.dataset.statusUrl) {
        return;
    }

    const elements = {
        routerType: document.getElementById("watchdog-router-type"),
        enabled: document.getElementById("watchdog-enabled"),
        reconnectEnabled: document.getElementById("watchdog-reconnect-enabled"),
        wanAddress: document.getElementById("watchdog-wan-address"),
        wanClassification: document.getElementById("watchdog-wan-classification"),
        routerUptime: document.getElementById("watchdog-router-uptime"),
        reconnectStatus: document.getElementById("watchdog-reconnect-status"),
        reconnectTimer: document.getElementById("watchdog-reconnect-timer"),
        reconnectOutcome: document.getElementById("watchdog-reconnect-outcome"),
        reconnectAttempts: document.getElementById("watchdog-reconnect-attempts"),
        lastSuccessfulCheck: document.getElementById("watchdog-last-successful-check"),
        reconnectButton: document.getElementById("watchdog-reconnect-button")
    };

    let reconnectStartedAt = null;
    let refreshing = false;

    function formatTimestamp(value) {
        if (!value) {
            return "—";
        }

        const date = new Date(value);
        if (Number.isNaN(date.getTime())) {
            return value;
        }

        return date.toISOString().replace("T", " ").replace(/\.\d{3}Z$/, "Z");
    }

    function formatElapsed(milliseconds) {
        const totalSeconds = Math.max(0, Math.floor(milliseconds / 1000));
        const hours = Math.floor(totalSeconds / 3600);
        const minutes = Math.floor((totalSeconds % 3600) / 60);
        const seconds = totalSeconds % 60;

        return `${String(hours).padStart(2, "0")}:${String(minutes).padStart(2, "0")}:${String(seconds).padStart(2, "0")}`;
    }

    function updateTimer() {
        if (!elements.reconnectTimer) {
            return;
        }

        if (reconnectStartedAt === null) {
            elements.reconnectTimer.hidden = true;
            elements.reconnectTimer.textContent = "";
            return;
        }

        elements.reconnectTimer.hidden = false;
        elements.reconnectTimer.textContent = ` (${formatElapsed(Date.now() - reconnectStartedAt)})`;
    }

    function applyStatus(status) {
        if (elements.routerType) {
            elements.routerType.textContent = status.routerType ?? "—";
        }
        if (elements.enabled) {
            elements.enabled.textContent = status.enabled ? "Enabled" : "Disabled";
        }
        if (elements.reconnectEnabled) {
            elements.reconnectEnabled.textContent = status.reconnectEnabled ? "Enabled" : "Disabled";
        }
        if (elements.wanAddress) {
            elements.wanAddress.textContent = status.wanAddress ?? "—";
        }
        if (elements.wanClassification) {
            elements.wanClassification.textContent = status.wanClassification ?? "—";
        }
        if (elements.routerUptime) {
            elements.routerUptime.textContent = status.routerUptime ?? "—";
        }
        if (elements.reconnectStatus) {
            elements.reconnectStatus.textContent = status.reconnectStatus ?? "—";
        }
        if (elements.reconnectOutcome) {
            elements.reconnectOutcome.textContent = status.lastReconnectOutcome ?? "—";
        }
        if (elements.reconnectAttempts) {
            elements.reconnectAttempts.textContent =
                `${status.failedReconnectAttempts ?? 0} / ${status.maxReconnectAttempts ?? 0}`;
        }
        if (elements.lastSuccessfulCheck) {
            elements.lastSuccessfulCheck.textContent = formatTimestamp(status.lastSuccessfulCheck);
        }
        if (elements.reconnectButton) {
            elements.reconnectButton.disabled = !status.canReconnect;
        }

        reconnectStartedAt = status.reconnectStartedAt ? Date.parse(status.reconnectStartedAt) : null;
        if (Number.isNaN(reconnectStartedAt)) {
            reconnectStartedAt = null;
        }

        updateTimer();
    }

    async function refresh() {
        if (refreshing) {
            return;
        }

        refreshing = true;

        try {
            const response = await fetch(section.dataset.statusUrl, {
                cache: "no-store",
                headers: { "Accept": "application/json" }
            });

            if (response.ok) {
                applyStatus(await response.json());
            }
        } catch {
            // Keep the last known state; the next interval retries.
        } finally {
            refreshing = false;
        }
    }

    window.setInterval(updateTimer, 1000);
    window.setInterval(refresh, 10000);
    refresh();
})();
