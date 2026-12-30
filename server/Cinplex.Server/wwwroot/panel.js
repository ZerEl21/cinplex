document.addEventListener("submit", event => {
    const form = event.target;
    if (form.matches("[data-picker]")) {
        form.querySelector("button").disabled = true;
    } else if (form.matches(".remove") &&
        !confirm("Убрать «" + form.dataset.path + "» из списка?\nФайлы на диске останутся на месте.")) {
        event.preventDefault();
    }
});

window.addEventListener("pageshow", () => {
    const picker = document.querySelector("[data-picker] button");
    if (picker) picker.disabled = false;
});

function parsePanel(html) {
    const page = document.createElement("template");
    page.innerHTML = html;
    return page.content;
}

const refresh = document.getElementById("refresh-dialog");
const options = refresh.querySelector("[data-refresh-content]");
let refreshTimer;
let refreshing = false;
async function loadRefresh(form) {
    if (refreshing) return;
    refreshing = true;
    clearTimeout(refreshTimer);
    const focus = document.activeElement.id;
    const link = document.querySelector(".refresh-link");
    try {
        if (form) form.querySelector("button").disabled = true;
        const response = await fetch(form?.action ?? link.href, form ? { method: "POST", body: new FormData(form) } : {});
        if (!response.ok) throw new Error();
        const content = parsePanel(await response.text()).querySelector(".refresh-options");
        if (!content) throw new Error();
        options.replaceChildren(content);
        if (focus) document.getElementById(focus)?.focus({ preventScroll: true });
        if (refresh.open && options.querySelector('[data-refresh-busy="true"]'))
            refreshTimer = setTimeout(loadRefresh, 1500);
        else if (refresh.open && options.querySelector('[data-refresh-paused="true"]'))
            refreshTimer = setTimeout(loadRefresh, 30000);
    } catch {
        options.textContent = "Нет ответа сервера. Откройте окно ещё раз, чтобы проверить состояние медиатеки.";
    } finally {
        refreshing = false;
    }
}

function simpleClick(event) {
    return event.button === 0 && !event.ctrlKey && !event.metaKey && !event.shiftKey && !event.altKey;
}
document.querySelector(".refresh-link").addEventListener("click", event => {
    if (!simpleClick(event) || !refresh.showModal) return;
    event.preventDefault();
    options.textContent = "Проверяем состояние медиатеки…";
    refresh.showModal();
    loadRefresh();
});
refresh.addEventListener("close", () => clearTimeout(refreshTimer));
refresh.addEventListener("click", event => {
    if (event.target === refresh) refresh.close();
});
options.addEventListener("submit", event => {
    event.preventDefault();
    loadRefresh(event.target);
});

const updateForm = document.querySelector("[data-server-update]");
if (updateForm) {
    const button = updateForm.querySelector("button");
    const status = updateForm.querySelector("[role=status]");
    let version = null;
    updateForm.addEventListener("submit", async event => {
        event.preventDefault();
        if (button.disabled) return;
        const data = new FormData(updateForm);
        if (version) data.set("version", version);
        button.disabled = true;
        status.textContent = version ? "Скачиваем и проверяем установщик…" : "Проверяем обновления…";
        try {
            const response = await fetch(updateForm.action, { method: "POST", body: data });
            if (!response.ok) throw new Error();
            const result = await response.json();
            status.textContent = result.message;
            if (result.installing) {
                button.hidden = true;
                return;
            }
            version = result.version;
        } catch {
            version = null;
            status.textContent = "Нет связи с сервером. Откройте панель через значок в трее.";
        }
        button.textContent = version ? "Обновить до " + version : "Проверить обновления";
        button.disabled = false;
    });
}

// Ключ API не является паролем для входа в панель. В Chrome поле всегда текстовое.
function setupProvider(provider) {
    const form = provider.querySelector(".key-form");
    const field = form.querySelector(".provider-key");
    const eye = form.querySelector(".show-key");
    const label = eye.title;
    const check = form.querySelector('[value="check"]');
    const feedback = provider.querySelector(".feedback");
    const nativeMask = getComputedStyle(field).getPropertyValue("-webkit-text-security") !== "disc";
    let pending;

    function mask(visible) {
        field.classList.toggle("revealed", visible);
        if (nativeMask) field.type = visible ? "text" : "password";
        eye.setAttribute("aria-pressed", String(visible));
        eye.title = visible ? label.replace("Показать", "Скрыть") : label;
        eye.setAttribute("aria-label", eye.title);
    }
    function hide() {
        pending?.abort();
        pending = null;
        if (field.readOnly) field.value = "";
        field.readOnly = false;
        field.name = "key";
        mask(false);
    }
    mask(false);
    for (const type of ["copy", "cut", "dragstart"]) {
        field.addEventListener(type, event => {
            if (!field.classList.contains("revealed")) event.preventDefault();
        });
    }
    provider.addEventListener("toggle", () => { if (!provider.open) hide(); });
    provider.addEventListener("mask", hide);
    eye.hidden = false;
    const remove = provider.querySelector(".danger");
    if (remove) remove.hidden = false;
    eye.addEventListener("click", async () => {
        if (pending || field.classList.contains("revealed")) {
            hide();
            return;
        }
        if (field.value || field.dataset.saved !== "true") {
            mask(true);
            field.focus();
            return;
        }
        const controller = new AbortController();
        pending = controller;
        field.readOnly = true;
        field.removeAttribute("name");
        const body = new FormData(form);
        body.set("action", "show");
        try {
            const response = await fetch(location.pathname, {
                method: "POST", body, cache: "no-store", redirect: "error", signal: controller.signal
            });
            if (!response.ok || !response.headers.get("content-type")?.startsWith("text/plain"))
                throw new Error();
            const value = await response.text();
            if (controller.signal.aborted) return;
            mask(true);
            field.value = value;
            field.select();
        } catch {
            if (!controller.signal.aborted) {
                hide();
                feedback.textContent = "Не удалось прочитать сохранённый ключ.";
            }
        } finally {
            if (pending === controller) pending = null;
        }
    });

    const resets = form.querySelectorAll(".reset-address");
    const protocol = form.querySelector("#llm-protocol");
    const switches = provider.querySelectorAll('[role="switch"]');
    function sync() {
        if (protocol) {
            const chat = protocol.value === "chat";
            for (const element of form.querySelectorAll("[data-llm-web]")) element.hidden = chat;
            form.querySelector("[data-llm-chat]").hidden = !chat;
        }
        for (const reset of resets) {
            const input = document.getElementById(reset.getAttribute("aria-controls"));
            reset.hidden = input.value === reset.dataset.default;
        }
        const dirty = [...form.querySelectorAll("input:not([type=hidden])")]
            .some(input => !input.readOnly && input.value !== input.defaultValue) ||
            [...form.querySelectorAll("select")].some(select => !select.selectedOptions[0]?.defaultSelected);
        form.querySelector('[value="save"]').disabled = !dirty;
        if (check) check.disabled = dirty;
        for (const control of switches) control.disabled = dirty || field.dataset.saved !== "true";
        return dirty;
    }
    for (const reset of resets) {
        reset.addEventListener("click", () => {
            const input = document.getElementById(reset.getAttribute("aria-controls"));
            input.value = reset.dataset.default;
            input.dispatchEvent(new Event("input", { bubbles: true }));
            input.focus();
        });
    }
    sync();
    form.addEventListener("input", () => {
        feedback.textContent = sync() ? (protocol ? "Сохраните изменения перед переключением задач или проверкой." :
            "Сохраните изменения перед проверкой.") : "";
    });
    provider.addEventListener("submit", async event => {
        event.preventDefault();
        const button = event.submitter;
        if (!button || button.disabled) return;
        if (button.dataset.confirm && !confirm(button.dataset.confirm)) return;
        if (event.target !== form && sync() && !confirm("Отменить несохранённые изменения?")) return;
        hide();
        const body = new FormData(event.target, button);
        const controls = provider.querySelectorAll("input, button, select");
        for (const control of controls) control.disabled = true;
        feedback.textContent = button.value === "check" ? "Проверяем подключение…" : "Сохраняем…";
        try {
            const response = await fetch(location.pathname, { method: "POST", body });
            if (!response.ok) throw new Error();
            const page = parsePanel(await response.text());
            const updated = page.getElementById(provider.id);
            if (!updated) throw new Error();
            const error = updated.querySelector("[role=alert]");
            if (error) {
                feedback.replaceChildren(error);
                feedback.scrollIntoView({ block: "nearest" });
                return;
            }
            for (const other of document.querySelectorAll(".provider")) {
                if (other !== provider)
                    other.querySelector("summary").replaceWith(page.getElementById(other.id).querySelector("summary"));
            }
            updated.open = provider.open;
            provider.replaceWith(updated);
            setupProvider(updated);
            if (updated.open) {
                if (button.matches('[role="switch"]')) {
                    document.getElementById(button.id)?.focus({ preventScroll: true });
                    return;
                }
                const target = updated.querySelector('button:enabled[value="' + button.value + '"]') ??
                    updated.querySelector('[value="check"]') ?? updated.querySelector("summary");
                target.focus({ preventScroll: true });
                updated.querySelector(".feedback").scrollIntoView({ block: "nearest" });
            }
        } catch {
            feedback.textContent = "Нет ответа Cinplex Server. Проверьте, запущен ли сервер.";
        } finally {
            if (provider.isConnected) {
                for (const control of controls) control.disabled = false;
                sync();
            }
        }
    });
}
for (const provider of document.querySelectorAll(".provider")) setupProvider(provider);
function maskKeys() {
    for (const provider of document.querySelectorAll(".provider")) provider.dispatchEvent(new Event("mask"));
}
window.addEventListener("pagehide", () => {
    maskKeys();
    for (const field of document.querySelectorAll(".provider-key")) field.value = "";
});
document.addEventListener("visibilitychange", () => { if (document.hidden) maskKeys(); });

const indicator = document.querySelector("[data-tv-status]");
const devicePage = document.querySelector("[data-devices]");
async function updateNetwork() {
    try {
        if (document.hidden) return;
        const response = await fetch("/tv-status");
        if (!response.ok) throw new Error();
        const status = await response.json();
        if (devicePage && devicePage.dataset.devices !== status.label) location.reload();
        if (indicator) {
            indicator.textContent = status.label;
            indicator.className = "state " + status.style;
        }
    } catch {
        if (indicator) {
            indicator.className = "state missing";
            indicator.textContent = "Нет связи с сервером";
        }
    } finally {
        setTimeout(updateNetwork, 5000);
    }
}
if (document.querySelector("[data-waiting-for-tv]"))
    setTimeout(() => location.reload(), 2500);
else if (indicator || devicePage)
    setTimeout(updateNetwork, 5000);

let timer;
let request;

const artworkSelector = ".poster img, .backdrop img, .title-logo, .small-poster, .episode-still";
function hideMissingImage(img) {
    if (img.matches?.(artworkSelector)) (img.closest(".still-link") ?? img).remove();
}
document.addEventListener("error", event => hideMissingImage(event.target), true);
for (const img of document.querySelectorAll(artworkSelector)) {
    if (img.complete && !img.naturalWidth) hideMissingImage(img);
}

document.addEventListener("click", event => {
    if (!event.target.closest(".seasons details"))
        document.querySelector(".seasons details[open]")?.removeAttribute("open");
});
document.addEventListener("keydown", event => {
    if (event.key !== "Escape") return;
    const menu = document.querySelector(".seasons details[open]");
    if (menu) {
        menu.open = false;
        menu.querySelector("summary").focus();
    }
});

// Ссылки сохраняют адрес для открытия в новой вкладке. В текущей вкладке
// меняем только содержимое карточки, удерживая выбранную строку на месте.
document.addEventListener("click", event => {
    const link = event.target.closest(".catalog .video, .seasons nav a");
    if (!link || !simpleClick(event)) return;
    event.preventDefault();
    updateLibrary(link);
});

async function updateLibrary(selection) {
    const list = document.querySelector("[data-library]");
    if (!list) return;

    clearTimeout(timer);
    request?.abort();
    const current = new AbortController();
    request = current;
    try {
        if (!selection && document.hidden) return;
        if (!selection && !document.querySelector('[data-busy="true"]')) {
            const version = await fetch("/library-version", { signal: current.signal });
            if (!version.ok || await version.text() === list.dataset.revision) return;
        }
        const url = new URL(selection?.href ?? location.href);
        const season = list.querySelector(".seasons")?.dataset.season;
        if (season && !selection && !url.searchParams.has("season"))
            url.searchParams.set("season", season);
        const response = await fetch(url, { signal: current.signal });
        if (response.status === 404) {
            location.replace(list.dataset.index ?? "/videos");
            return;
        }
        if (!response.ok) throw new Error(response.statusText);

        // В шаблоне браузер не загружает картинки заново до сверки с текущей страницей.
        const page = parsePanel(await response.text());
        if (current.signal.aborted) return;
        const updated = page.querySelector("[data-library]");
        if (!updated) throw new Error("Список не найден");
        if (selection)
            history.replaceState(history.state, "", response.redirected ? response.url : url.pathname + url.search);
        else if (response.redirected && list.dataset.index === "/movies")
            history.replaceState(history.state, "", response.url + location.hash);
        if (list.dataset.index) document.title = page.querySelector("title").textContent;

        const focused = document.activeElement;
        const link = focused.closest("a");
        const button = focused.closest("button");

        const position = window.scrollY;
        // Запоминаем строку у верхнего края. Новые названия и характеристики
        // выше неё не должны сдвигать читаемый фрагмент списка.
        const video = list.querySelector('.video[aria-expanded="true"]');
        const rows = ".tree-row, .entry[id], .series-row, .movie, .group-heading[id], #disc, #seasons";
        const first = [...list.querySelectorAll(rows)]
            .find(row => row.getBoundingClientRect().bottom > 0);
        const active = selection?.closest(".video, .seasons") ?? focused.closest(rows);
        const anchor = active && active.getBoundingClientRect().bottom > 0 && active.getBoundingClientRect().top < innerHeight
            ? active : video && video.getBoundingClientRect().top <= 20 &&
                list.querySelector(".technical")?.getBoundingClientRect().bottom > 0 ? video : first;
        const offset = anchor?.getBoundingClientRect().top;
        if (!selection) {
            for (const selector of [".disc-panel > details", ".track-group", ".seasons details"]) {
                const before = list.querySelectorAll(selector);
                updated.querySelectorAll(selector).forEach((details, i) => {
                    if (before[i]) details.open = before[i].open;
                });
            }
        }
        const offsets = selection ? [] : [".disc-scroll", ".playlist-list", ".track-scroll"].flatMap(selector => {
            const after = updated.querySelectorAll(selector);
            return [...list.querySelectorAll(selector)].map((pane, i) => [after[i], pane.scrollLeft, pane.scrollTop, pane === focused]);
        });
        // Перенос загруженного img в документ шаблона сбрасывает декодированную
        // картинку. Сначала переносим новый список без повторяющихся src.
        const images = new Map([...list.querySelectorAll(artworkSelector)].map(img => [img.getAttribute("src"), img]));
        const reuse = [];
        for (const img of updated.querySelectorAll(artworkSelector)) {
            const src = img.getAttribute("src");
            const previous = images.get(src);
            if (previous?.naturalWidth) {
                img.removeAttribute("src");
                reuse.push([img, previous]);
                images.delete(src);
            }
        }
        document.adoptNode(updated);
        for (const [img, previous] of reuse) img.replaceWith(previous);
        list.replaceWith(updated);
        for (const [pane, left, top, restoreFocus] of offsets) {
            pane?.scrollTo(left, top);
            if (restoreFocus) pane?.focus({ preventScroll: true });
        }
        if (selection && focused === selection) {
            const target = selection.id ? document.getElementById(selection.id) : updated.querySelector(".seasons summary");
            target?.focus({ preventScroll: true });
        }
        else if (list.contains(focused)) {
            let target = focused.id ? document.getElementById(focused.id) : null;
            if (!target && link) target = [...updated.querySelectorAll("a")].find(a => a.href === link.href);
            if (button) target = [...updated.querySelectorAll("button")].find(b => b.form?.action === button.form?.action);
            if (focused.matches("summary")) target = updated.querySelectorAll("summary")[[...list.querySelectorAll("summary")].indexOf(focused)];
            target?.focus({ preventScroll: true });
        }
        const next = anchor && (offset <= 100 || anchor === active) && document.getElementById(anchor.id);
        if (next) window.scrollBy(0, next.getBoundingClientRect().top - offset);
        else window.scrollTo(window.scrollX, position);
    } catch {
        if (selection && !current.signal.aborted) location.assign(selection.href);
    } finally {
        if (request === current) {
            request = null;
            const busy = document.querySelector('[data-busy="true"]');
            timer = setTimeout(updateLibrary, busy ? 1500 : 4000);
        }
    }
}

timer = setTimeout(updateLibrary, 1500);
document.addEventListener("visibilitychange", () => {
    if (!document.hidden && !request) updateLibrary();
});
