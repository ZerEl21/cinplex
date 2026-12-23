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
    updateForm.requestSubmit();
}

// Маска — placeholder. Полученный по запросу секрет не отправляем обратно
// в форме замены и очищаем при сворачивании блока или уходе со страницы.
for (const button of document.querySelectorAll(".show-key")) {
    const field = document.getElementById(button.getAttribute("aria-controls"));
    const form = button.form;
    const save = form.querySelector('button[value="save"]');
    const label = button.textContent;
    let pending;
    function hide() {
        pending?.abort();
        pending = null;
        if (field.readOnly) field.value = "";
        field.type = "password";
        field.name = "key";
        field.readOnly = false;
        save.disabled = false;
        button.textContent = label;
        button.setAttribute("aria-pressed", "false");
    }
    button.hidden = false;
    button.addEventListener("click", async () => {
        if (pending || field.type === "text") {
            hide();
            return;
        }
        button.textContent = "Скрыть";
        button.setAttribute("aria-pressed", "true");
        if (field.value) {
            field.type = "text";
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
            field.type = "text";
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
        if (scanFocused) updated.querySelector("button.scan")?.focus({ preventScroll: true });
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
            alert("Не удалось получить ответ сервера. Обновите страницу и проверьте состояние сканирования.");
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
