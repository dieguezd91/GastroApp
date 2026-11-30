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

    return {
        ok: true,
        sessionId: payload ? payload.sessionId : null,
        username: payload ? payload.username : username
    };
}

export async function registerBusiness(businessName, businessSlug, username, password, displayName, taxCondition) {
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
            taxCondition: taxCondition === null || taxCondition === undefined || taxCondition === "" ? null : Number(taxCondition)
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

    return {
        ok: true,
        sessionId: payload ? payload.sessionId : null,
        username: payload ? payload.username : username,
        businessSlug: payload ? payload.businessSlug : businessSlug
    };
}

export async function logoutSession() {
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
