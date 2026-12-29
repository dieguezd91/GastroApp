// Keeps on this device the collection point it charges at (read by CashTerminal when the page loads).
export function remember(cookie, point) {
    const secure = location.protocol === 'https:' ? '; Secure' : '';
    document.cookie = `${cookie}=${encodeURIComponent(point)}; Path=/; Max-Age=31536000; SameSite=Lax${secure}`;
}
