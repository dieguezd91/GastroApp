// The page needs its connection to the server: while it is lost nothing can be used, and it comes back by itself.
const dialog = document.getElementById("components-reconnect-modal");
let retry;

const tryAgain = async () => {
    clearTimeout(retry);
    try {
        // False means that the server answered but no longer has this session: it restarted, or too long went by.
        if (await Blazor.reconnect() === false) location.reload();
    } catch {
        retry = setTimeout(tryAgain, 5000);
    }
};

dialog.addEventListener("cancel", event => event.preventDefault());
dialog.addEventListener("components-reconnect-state-changed", event => {
    switch (event.detail.state) {
        case "show":
            if (!dialog.open) dialog.showModal();
            break;
        case "hide":
            clearTimeout(retry);
            dialog.close();
            break;
        case "failed":
            tryAgain();
            break;
        case "rejected":
            location.reload();
            break;
    }
});

// A phone that was locked retries at once instead of waiting for its turn.
document.addEventListener("visibilitychange", () => {
    if (document.visibilityState === "visible" && dialog.open) tryAgain();
});
