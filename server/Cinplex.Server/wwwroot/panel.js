document.addEventListener("submit", event => {
    const form = event.target;
    if (form.querySelector("button.scan")) {
        event.preventDefault();
        updateLibrary(form);
    } else if (form.matches(".remove") &&
        !confirm("Убрать «" + form.dataset.path + "» из списка?\nФайлы на диске останутся на месте.")) {
        event.preventDefault();
    }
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
for (const form of document.querySelectorAll(".key-form")) {
    const field = form.querySelector(".provider-key");
    const nativeMask = getComputedStyle(field).getPropertyValue("-webkit-text-security") !== "disc";
    function reveal(visible) {
        field.classList.toggle("revealed", visible);
        if (nativeMask) field.type = visible ? "text" : "password";
    }
    reveal(false);
    for (const type of ["copy", "cut", "dragstart"]) {
        field.addEventListener(type, event => {
            if (!field.classList.contains("revealed")) event.preventDefault();
        });
    }

    // У TMDB при первом подключении кнопка и адрес находятся вне формы токена.
    const controls = Array.from(form.elements).filter(el => el.type !== "hidden");
    const save = controls.find(el => el.matches('button[value="save"], button[value="saveApi"]'));
    const error = form.querySelector("[role=alert]");
    const button = form.querySelector(".show-key");
    form.addEventListener("submit", async event => {
        event.preventDefault();
        if (field.disabled || field.readOnly || !save) return;
        if (button) hide();
        const body = new FormData(form);
        body.set("action", save.value);
        form.closest(".connection").querySelectorAll(":scope > [role=alert], :scope > [role=status]")
            .forEach(message => message.remove());
        error.hidden = true;
        error.textContent = "";
        for (const control of controls) control.disabled = true;
        const text = save.textContent;
        save.textContent = "Проверяем…";
        try {
            const response = await fetch("/settings", {
                method: "POST", body, headers: { Accept: "application/json" }, redirect: "error", cache: "no-store"
            });
            if (!response.ok) throw new Error();
            const result = await response.json();
            if (result.updated) {
                field.value = "";
                location.assign("/settings?updated=" + encodeURIComponent(result.updated));
                return;
            }
            error.textContent = result.error;
        } catch {
            error.textContent = "Не удалось получить ответ Cinplex Server. Проверьте, запущен ли сервер.";
        } finally {
            error.hidden = !error.textContent;
            for (const control of controls) control.disabled = false;
            save.textContent = text;
        }
    });
    window.addEventListener("pagehide", () => { field.value = ""; });
    if (!button) continue;

    // Сохранённый ключ показываем только по запросу и исключаем из формы замены.
    const label = button.textContent;
    let pending;
    function hide() {
        pending?.abort();
        pending = null;
        if (field.readOnly) field.value = "";
        reveal(false);
        field.name = "key";
        field.readOnly = false;
        save.disabled = field.disabled;
        button.textContent = label;
        button.setAttribute("aria-pressed", "false");
    }
    button.hidden = false;
    button.addEventListener("click", async () => {
        if (pending || field.classList.contains("revealed")) {
            hide();
            return;
        }
        button.textContent = "Скрыть";
        button.setAttribute("aria-pressed", "true");
        if (field.value) {
            reveal(true);
            return;
        }
        const controller = new AbortController();
        pending = controller;
        field.readOnly = true;
        field.removeAttribute("name");
        save.disabled = true;
        const body = new FormData(form);
        body.set("action", "show");
        try {
            const response = await fetch("/settings", {
                method: "POST",
                body,
                cache: "no-store",
                redirect: "error",
                signal: controller.signal
            });
            if (!response.ok || !response.headers.get("content-type")?.startsWith("text/plain"))
                throw new Error();
            const value = await response.text();
            if (controller.signal.aborted) return;
            reveal(true);
            field.value = value;
            field.select();
        } catch {
            if (!controller.signal.aborted) {
                hide();
                alert("Не удалось прочитать сохранённый ключ. Обновите страницу и повторите попытку.");
            }
        } finally {
            if (pending === controller) pending = null;
        }
    });
    const details = button.closest("details");
    details.addEventListener("toggle", () => { if (!details.open) hide(); });
    window.addEventListener("pagehide", hide);
    document.addEventListener("visibilitychange", () => { if (document.hidden) hide(); });
}

// В ожидании обновляем саму страницу устройств. На других экранах
// смена сети не должна прерывать ввод, поиск или чтение характеристик.
const network = document.querySelector(".network");
const indicator = network.querySelector(".state");
const devicePage = document.querySelector("[data-devices]");
async function updateNetwork() {
    try {
        if (document.hidden) return;
        const response = await fetch("/tv-status");
        if (!response.ok) throw new Error();
        const status = await response.json();
        if (devicePage && indicator.textContent !== status.label) {
            location.reload();
            return;
        }
        if (indicator.textContent !== status.label) indicator.textContent = status.label;
        indicator.className = "state " + status.style;
        network.title = status.detail;
        const detail = document.querySelector("[data-tv-detail]");
        if (detail) detail.textContent = status.detail;
    } catch {
        indicator.className = "state missing";
        indicator.textContent = "Нет связи с сервером";
        network.title = "Проверьте, запущен ли Cinplex Server.";
    } finally {
        setTimeout(updateNetwork, 5000);
    }
}
if (document.querySelector("[data-waiting-for-tv]"))
    setTimeout(() => location.reload(), 2500);
else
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

// Ручной запуск и опрос обновляют один и тот же список без перехода на новую страницу.
async function updateLibrary(form) {
    const list = document.querySelector("[data-library]");
    if (!list) return;

    clearTimeout(timer);
    request?.abort();
    const current = new AbortController();
    request = current;
    try {
        if (!form && document.hidden) return;
        if (!form && !document.querySelector('[data-busy="true"]')) {
            const version = await fetch("/library-version", { signal: current.signal });
            if (!version.ok || await version.text() === list.dataset.revision) return;
        }
        const url = new URL(form?.action ?? location.href);
        const season = list.querySelector(".seasons [aria-current]");
        if (season && !form && !url.searchParams.has("season"))
            url.searchParams.set("season", new URL(season.href).searchParams.get("season"));
        const response = await fetch(url, {
            method: form ? "POST" : "GET",
            body: form ? new FormData(form) : null,
            signal: current.signal
        });
        if (response.status === 404) {
            location.replace(list.dataset.index ?? "/videos");
            return;
        }
        if (!response.ok) throw new Error(response.statusText);

        // В шаблоне браузер не загружает картинки заново до сверки с текущей страницей.
        const page = document.createElement("template");
        page.innerHTML = await response.text();
        if (current.signal.aborted) return;
        const updated = page.content.querySelector("[data-library]");
        if (!updated) throw new Error("Список не найден");
        if (!form && response.redirected && list.dataset.index === "/movies")
            history.replaceState(history.state, "", response.url + location.hash);
        if (list.dataset.index) document.title = page.content.querySelector("title").textContent;

        const focused = document.activeElement;
        const scanFocused = focused.matches("button.scan");
        const link = focused.closest("a");
        const button = focused.closest("button");

        const position = window.scrollY;
        // Запоминаем строку у верхнего края. Новые названия и характеристики
        // выше неё не должны сдвигать читаемый фрагмент списка.
        const video = list.querySelector('.video[aria-expanded="true"]');
        const rows = ".tree-row, .entry[id], .movie, .group-heading[id], #disc, #seasons";
        const first = [...list.querySelectorAll(rows)]
            .find(row => row.getBoundingClientRect().bottom > 0);
        const active = focused.closest(rows);
        const anchor = active && active.getBoundingClientRect().bottom > 0 && active.getBoundingClientRect().top < innerHeight
            ? active : video && video.getBoundingClientRect().top <= 20 &&
                list.querySelector(".technical")?.getBoundingClientRect().bottom > 0 ? video : first;
        const offset = anchor?.getBoundingClientRect().top;
        const expanded = list.querySelector(".disc-panel details")?.open;
        const details = updated.querySelector(".disc-panel details");
        if (expanded !== undefined && details) details.open = expanded;
        const offsets = [".disc-scroll", ".playlist-list", ".track-scroll"].flatMap(selector => {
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
        if (scanFocused) {
            const selector = focused.id === "refresh-metadata" ? "#refresh-metadata" : "button.scan";
            updated.querySelector(selector)?.focus({ preventScroll: true });
        }
        else if (list.contains(focused)) {
            let target = focused.id ? document.getElementById(focused.id) : null;
            if (!target && link) target = [...updated.querySelectorAll("a")].find(a => a.href === link.href);
            if (button) target = [...updated.querySelectorAll("button")].find(b => b.form?.action === button.form?.action);
            if (focused.matches("summary")) target = updated.querySelector("summary");
            target?.focus({ preventScroll: true });
        }
        const next = anchor && (offset <= 100 || anchor === active) && document.getElementById(anchor.id);
        if (next) window.scrollBy(0, next.getBoundingClientRect().top - offset);
        else window.scrollTo(window.scrollX, position);
    } catch {
        if (form && !current.signal.aborted)
            alert(form.querySelector("#refresh-metadata")
                ? "Не удалось получить ответ сервера. Обновите страницу и проверьте состояние обновления метаданных."
                : "Не удалось получить ответ сервера. Обновите страницу и проверьте состояние сканирования.");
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
