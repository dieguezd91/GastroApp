const LAST_BUSINESS_KEY = "gastroapp.lastBusinessSlug";

function rememberBusinessSlug(slug) {
    try {
        const clean = (slug || "").trim().toLowerCase();
        if (clean) {
            window.localStorage.setItem(LAST_BUSINESS_KEY, clean);
        }
    } catch {
        // Ignore storage restrictions.
    }
}

function clearRememberedBusinessSlug() {
    try {
        window.localStorage.removeItem(LAST_BUSINESS_KEY);
    } catch {
        // Ignore storage restrictions.
    }
}

export function getLastBusinessSlug() {
    try {
        return window.localStorage.getItem(LAST_BUSINESS_KEY) || "";
    } catch {
        return "";
    }
}

export async function loginSession(businessSlug, username, password) {
    const response = await fetch("/api/auth/session", {
        method: "POST",
        credentials: "same-origin",
        headers: {
            "Content-Type": "application/json",
            "X-GastroApp-Request": "1"
        },
        body: JSON.stringify({
            businessSlug: businessSlug || null,
            username: username || "",
            password: password || ""
        })
    });

    let payload = null;
    try {
        payload = await response.json();
    } catch {
        payload = null;
    }

    if (!response.ok) {
        return {
            ok: false,
            error: payload && payload.error ? payload.error : "Usuario o contraseña incorrectos"
        };
    }

    const resolvedLoginSlug = payload && payload.businessSlug ? payload.businessSlug : businessSlug;
    if (resolvedLoginSlug && resolvedLoginSlug.trim()) {
        rememberBusinessSlug(resolvedLoginSlug);
    } else {
        clearRememberedBusinessSlug();
    }

    return {
        ok: true,
        sessionId: payload ? payload.sessionId : null,
        username: payload ? payload.username : username
    };
}

export async function registerBusiness(businessName, businessSlug, username, password, displayName, taxCondition, planTier) {
    const response = await fetch("/api/auth/register", {
        method: "POST",
        credentials: "same-origin",
        headers: {
            "Content-Type": "application/json",
            "X-GastroApp-Request": "1"
        },
        body: JSON.stringify({
            businessName: businessName || "",
            businessSlug: businessSlug || "",
            username: username || "",
            password: password || "",
            displayName: displayName || null,
            taxCondition: taxCondition === null || taxCondition === undefined || taxCondition === "" ? null : Number(taxCondition),
            planTier: planTier === null || planTier === undefined || planTier === "" ? null : Number(planTier)
        })
    });

    let payload = null;
    try {
        payload = await response.json();
    } catch {
        payload = null;
    }

    if (!response.ok) {
        return {
            ok: false,
            error: payload && payload.error ? payload.error : "No pudimos crear tu negocio. Revisá los datos."
        };
    }

    const resolvedSlug = payload && payload.businessSlug ? payload.businessSlug : businessSlug;
    rememberBusinessSlug(resolvedSlug);

    return {
        ok: true,
        sessionId: payload ? payload.sessionId : null,
        username: payload ? payload.username : username,
        businessSlug: resolvedSlug
    };
}

export async function logoutSession() {
    clearRememberedBusinessSlug();
    try {
        await fetch("/api/auth/logout", {
            method: "POST",
            credentials: "same-origin",
            headers: {
                "X-GastroApp-Request": "1"
            }
        });
    } catch {
        // Server-side circuit logout already revoked the session.
    }
}

export async function switchOperatorByPin(userId, pin) {
    const response = await fetch("/api/auth/pin-switch", {
        method: "POST",
        credentials: "same-origin",
        headers: {
            "Content-Type": "application/json",
            "X-GastroApp-Request": "1"
        },
        body: JSON.stringify({
            userId: Number(userId || 0),
            pin: String(pin || "")
        })
    });

    let payload = null;
    try {
        payload = await response.json();
    } catch {
        payload = null;
    }

    if (!response.ok) {
        return {
            ok: false,
            error: payload && payload.error ? payload.error : "PIN o usuario inválido para este negocio."
        };
    }

    return {
        ok: true,
        sessionId: payload ? payload.sessionId : null,
        username: payload ? payload.username : null
    };
}

export async function enterDemoSession(role = "owner") {
    clearRememberedBusinessSlug();
    const response = await fetch("/api/auth/demo", {
        method: "POST",
        credentials: "same-origin",
        headers: {
            "Content-Type": "application/json",
            "X-GastroApp-Request": "1"
        },
        body: JSON.stringify({
            role: role || "owner"
        })
    });

    let payload = null;
    try {
        payload = await response.json();
    } catch {
        payload = null;
    }

    if (!response.ok) {
        return {
            ok: false,
            error: payload && payload.error ? payload.error : "No pudimos abrir la demostración en este momento."
        };
    }

    return {
        ok: true,
        sessionId: payload ? payload.sessionId : null,
        username: payload ? payload.username : null
    };
}

export async function resetDemoData() {
    const response = await fetch("/api/demo/reset", {
        method: "POST",
        credentials: "same-origin",
        headers: {
            "X-GastroApp-Request": "1"
        }
    });

    let payload = null;
    try {
        payload = await response.json();
    } catch {
        payload = null;
    }

    if (!response.ok) {
        return {
            ok: false,
            error: payload && payload.error ? payload.error : "No pudimos restaurar los datos de la demo."
        };
    }

    return {
        ok: true,
        resetAtUtc: payload ? payload.resetAtUtc : null
    };
}
