function decodeBase64Url(value) {
    const base64 = value.replace(/-/g, "+").replace(/_/g, "/");
    const padded = base64 + "=".repeat((4 - base64.length % 4) % 4);
    return Uint8Array.from(atob(padded), character => character.charCodeAt(0));
}

function encodeBase64Url(buffer) {
    const bytes = new Uint8Array(buffer);
    let binary = "";
    for (let offset = 0; offset < bytes.length; offset += 0x8000) {
        binary += String.fromCharCode(...bytes.subarray(offset, offset + 0x8000));
    }

    return btoa(binary).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/g, "");
}

function preparePublicKeyOptions(options, registration) {
    const result = {
        ...options,
        challenge: decodeBase64Url(options.challenge)
    };

    if (registration) {
        result.user = {
            ...options.user,
            id: decodeBase64Url(options.user.id)
        };
        result.excludeCredentials = (options.excludeCredentials ?? []).map(credential => ({
            ...credential,
            id: decodeBase64Url(credential.id)
        }));
    } else {
        result.allowCredentials = (options.allowCredentials ?? []).map(credential => ({
            ...credential,
            id: decodeBase64Url(credential.id)
        }));
    }

    return result;
}

function serializeCredential(credential) {
    const response = credential.response;
    const serializedResponse = {
        clientDataJSON: encodeBase64Url(response.clientDataJSON)
    };

    if ("attestationObject" in response) {
        serializedResponse.attestationObject = encodeBase64Url(response.attestationObject);
        serializedResponse.transports = response.getTransports?.() ?? [];
    } else {
        serializedResponse.authenticatorData = encodeBase64Url(response.authenticatorData);
        serializedResponse.signature = encodeBase64Url(response.signature);
        serializedResponse.userHandle = response.userHandle
            ? encodeBase64Url(response.userHandle)
            : null;
    }

    return {
        id: credential.id,
        rawId: encodeBase64Url(credential.rawId),
        type: credential.type,
        authenticatorAttachment: credential.authenticatorAttachment,
        clientExtensionResults: credential.getClientExtensionResults(),
        response: serializedResponse
    };
}

document.getElementById("passkey-login").addEventListener("submit", async event => {
    event.preventDefault();

    const form = event.currentTarget;
    const button = form.querySelector('button[type="submit"]');
    const message = document.getElementById("passkey-message");
    const userName = form.querySelector('[name="UserName"]').value.trim();
    const requestToken = form.querySelector('[name="__RequestVerificationToken"]').value;

    message.textContent = "";
    message.className = "mt-3";

    if (!window.PublicKeyCredential || !navigator.credentials) {
        message.textContent = "This browser does not support passkeys.";
        message.classList.add("text-danger");
        return;
    }

    button.disabled = true;
    try {
        const optionsResponse = await fetch(form.dataset.optionsUrl, {
            method: "POST",
            headers: {
                "Content-Type": "application/json",
                "RequestVerificationToken": requestToken
            },
            body: JSON.stringify({ userName })
        });
        const ceremony = await optionsResponse.json();
        if (!optionsResponse.ok) {
            throw new Error(ceremony.error ?? "Unable to start passkey sign-in.");
        }

        if (ceremony.mode === "register") {
            const credential = await navigator.credentials.create({
                publicKey: preparePublicKeyOptions(ceremony.options, true)
            });
            if (!credential) {
                throw new Error("Passkey registration was cancelled.");
            }

            const registerResponse = await fetch(form.dataset.registerUrl, {
                method: "POST",
                headers: {
                    "Content-Type": "application/json",
                    "RequestVerificationToken": requestToken
                },
                body: JSON.stringify(serializeCredential(credential))
            });
            const registration = await registerResponse.json();
            if (!registerResponse.ok) {
                throw new Error(registration.error ?? "Passkey registration failed.");
            }

            message.textContent = registration.message;
            message.classList.add("text-success");
            return;
        }

        if (ceremony.mode !== "authenticate") {
            throw new Error("The server returned an invalid passkey request.");
        }

        const credential = await navigator.credentials.get({
            publicKey: preparePublicKeyOptions(ceremony.options, false)
        });
        if (!credential) {
            throw new Error("Passkey sign-in was cancelled.");
        }

        const authenticateResponse = await fetch(form.dataset.authenticateUrl, {
            method: "POST",
            headers: {
                "Content-Type": "application/json",
                "RequestVerificationToken": requestToken
            },
            body: JSON.stringify(serializeCredential(credential))
        });
        const authentication = await authenticateResponse.json();
        if (!authenticateResponse.ok) {
            throw new Error(authentication.error ?? "Passkey sign-in failed.");
        }

        window.location.assign(authentication.redirectUrl);
    } catch (error) {
        message.textContent = error instanceof Error ? error.message : "Passkey sign-in failed.";
        message.classList.add("text-danger");
    } finally {
        button.disabled = false;
    }
});
