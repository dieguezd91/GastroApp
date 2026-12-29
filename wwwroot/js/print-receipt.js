export async function printReceiptHtml(html) {
    const frame = document.createElement("iframe");
    frame.style.position = "fixed";
    frame.style.right = "0";
    frame.style.bottom = "0";
    frame.style.width = "0";
    frame.style.height = "0";
    frame.style.border = "0";
    frame.setAttribute("aria-hidden", "true");
    document.body.appendChild(frame);

    const cleanup = () => {
        if (frame.parentNode) {
            frame.parentNode.removeChild(frame);
        }
    };

    try {
        const win = frame.contentWindow;
        const doc = win && win.document ? win.document : frame.contentDocument;
        if (!win || !doc) {
            cleanup();
            return false;
        }
        doc.open();
        doc.write(html || "");
        doc.close();
        // The QR code would be missing if the page printed before drawing it.
        await Promise.all([...doc.images].map(image => image.decode().catch(() => { })));
        win.onafterprint = cleanup;
        win.focus();
        win.print();
        setTimeout(cleanup, 60000);
        return true;
    } catch {
        cleanup();
        return false;
    }
}
