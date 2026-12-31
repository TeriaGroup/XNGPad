# XNGPad

Windows-пульт для локального [SearXNG](https://docs.searxng.org/) в Docker и MCP в [OpenCode](https://opencode.ai). JSON руками не правится.

A Windows remote for local [SearXNG](https://docs.searxng.org/) in Docker and MCP servers in [OpenCode](https://opencode.ai). No hand-editing JSON.

Релиз: [v1.6.0](https://github.com/TeriaGroup/XNGPad/releases/tag/v1.6.0)

---

## RU

### Что это

XNGPad сам не ищет в интернете. Он:

- проверяет Docker Desktop и поднимает SearXNG на `http://127.0.0.1:8888`
- ставит Node.js, Docker Desktop, OpenCode и Python 3.12, если их нет
- ставит Python 3.12 изолированно в `%LOCALAPPDATA%\XNGPad\runtime\python312`: PATH, ассоциация `.py` и системный Python не меняются
- разворачивает DeepSeek-мост (DeepSeek-Api-Free / OwnApi) без ручной возни с Python: окружение, зависимости, браузер, вход в браузере и провайдер `deepseek-free` в OpenCode (`deepseek-chat`, `deepseek-think`, `deepseek-search`, `deepseek-think-search`). Исходники берутся из `OwnApiSourceDir` в `settings.json` или из известной папки, иначе копируются в `%LOCALAPPDATA%\XNGPad\ownapi`
- перед запуском OpenCode поднимает его зависимости: OwnApi при включённом провайдере, Docker и SearXNG при MCP `searxng`/`docker-mcp`, KOMPAS, Mathcad, MATLAB, Mermaid, Node.js и Python для Office MCP
- проводит трафик компонентов, MCP, OpenCode и прокси удалённых MCP через прокси из настроек (`http://` или `socks5://`, логин/пароль, исключения)
- умеет ставить скрытый автозапуск при входе в Windows через Планировщик заданий от текущего пользователя: DeepSeek-мост, Docker + SearXNG, OpenCode с зависимостями (без окна консоли)
- пишет MCP в `%USERPROFILE%\.config\opencode\opencode.json`
- подтягивает каталог с [MCP Registry](https://registry.modelcontextprotocol.io/) и свой список
- в окне **Установка** один список и фильтр: все, добавленные, доступные, неинтересные, использованные, нужен ключ, без ключа, npx, удалённые
- удалённые MCP пускает через локальный прокси: OpenCode иначе отвергает их схемы
- для КОМПАС-3D при добавлении спрашивает инвайт и папку с `kStudy.exe`, затем сам запускает КОМПАС
- для Telegram, КОМПАС, Office, Elasticsearch и UFP есть пошаговый гайд в карточке «Подробнее». Telegram ставится локальным запуском: свой api_id, вход в браузере, код в приложении Telegram, запасной вход по QR
- для токенов открывает короткое окно и сам прописывает ключ
- MATLAB MCP ставится в уже установленный MATLAB. Сам MATLAB пад не качает
- Mathcad Prime 12 MCP открывает листы через штатный COM
- Mermaid пад ставит сам, без сломанного `npx`: сервер и браузер для схем
- заголовок окна рисуется в цвет сайдбара с собственными кнопками свернуть/развернуть/закрыть
- встроенный **Гайд** (кнопка в сайдбаре, в окне установки и в настройках): первый запуск, установка, DeepSeek, SearXNG, выход и лимиты, телефон, ошибки и где лежат логи/настройки
- окно **Установка** переработано: сверху показываются только недостающие основные компоненты (Node.js, Docker, OpenCode, DeepSeek), отдельной строкой с кнопкой «Установить»; готовые компоненты и лишние статусы не занимают место
- каталог MCP — одна понятная строка на сервер: название, описание, зелёная точка и «подключён» у установленных, справа одна кнопка «Установить» или «Убрать»; действия «Подробнее», «Токен», «Скрыть» — мелкие ссылки в той же строке
- вкладки каталога: «Все», «Установленные», «Без ключа», «Скрытые»; поиск идёт по названию, id и описанию, установленные серверы всегда наверху
- OpenCode определяется и из установленного десктоп-приложения (`opencode-cli.exe` в `%LocalAppData%\Programs\@opencode-aidesktop`), а не только из npm/PATH — кнопка установки больше не появляется при уже установленном OpenCode
- карточка прогресса с пояснением о фоновой установке и кнопка «Проверить снова» остались
- сообщения о статусе закреплены в шапке окна и не уезжают при прокрутке
- XNGPad запускает только десктопное приложение OpenCode (`opencode-desktop.exe`) и не открывает консоль с CLI; фоновое автопродолжение и команды WARP выполняются скрыто, без окон терминала
- обходы лимитов: WARP ротируется первым при каждой смене IP, Tor запускается с корректным torrc, автопродолжение сессии OpenCode вызывает `opencode run --session … --auto continue`; порт egress по умолчанию 18087/18088 (старый 41987 может быть зарезервирован Windows)
- на главной появилась карточка **«Обходы лимитов»**: текущий выход и IP, готовность Tor, журнал смен IP, события guard и кнопки «Сменить IP», «Проверить IP», «Обновить»
- пресеты обходов в настройках и карточке: «Только WARP», «WARP + Tor», «Телефон + WARP»; телефон по умолчанию выключен
- guard распознаёт больше формулировок лимитов (RU/EN/ZH: usage limit, quota exceeded, too many requests, HTTP 429, RESOURCE_EXHAUSTED), не тратит попытку на неподнятый Tor, продолжает сессию той же моделью из `opencode.json` и защищён от повторных срабатываний и зацикливания
- OpenCode не запускается вторым экземпляром; «Перезапустить OpenCode с прокси» поднимает egress и применяет прокси; в настройках есть кнопка **«Починить MCP»** и переключатель автозапуска Rune/OpenCode
- вход в DeepSeek повторяется при сбое с понятной ошибкой, упавший мост OwnApi поднимается автоматически, повтор 429 идёт через другой профиль/выход
- логи XNGPad и egress ротируются ограниченным размером, токены и пароли в логах маскируются; portable-версия сама проверяет новый релиз GitHub, скачивает `XNGPad.exe` и устанавливает его при следующем запуске
- в **Настройках** подписи не обрезаются, у разделов есть краткое пояснение, а тонкая настройка Tor/WARP/телефона/списков прокси убрана под «Дополнительно»
- вход в DeepSeek открывает браузер с профилем OwnApi, останавливая мост на время входа; если закрыть браузер без входа, ожидание сразу завершается ошибкой
- UI на русском и английском; описания с Registry в русском режиме переводятся

Docker внутрь себя не встраивает и молча не ставит. SearXNG слушает только localhost.

- 1.6.0: обходы лимитов поднимаются сами при старте XNGPad; карточка «Обходы» показывает модель автопродолжения, предпочтительный выход, ротации за час и статистику по выходам
- 1.6.0: ручной выбор выхода (авто / WARP / Tor / прокси) прямо из карточки; ротация по таймеру и лимит ротаций в час
- 1.6.0: выбор модели и агента для автопродолжения; очистка устаревших событий guard
- 1.6.0: проверка MCP настоящим рукопожатием (работает / не отвечает / упал), кнопка «Проверить MCP»
- 1.6.0: проверка обновлений вручную, SHA-256 и откат на прошлую версию, если новая не запустилась
- 1.6.0: диагностика одним нажатием (порты, компоненты, обходы, MCP, хвосты логов без секретов)
- 1.6.0: уведомления Windows о смене IP, лимитах и обновлениях; экспорт/импорт настроек и профили, зашифрованные DPAPI

### Как пользоваться

1. Скачай `XNGPad.exe` из [релизов](https://github.com/TeriaGroup/XNGPad/releases) (self-contained, .NET ставить не нужно).
2. **Скачать Docker** → установи Docker Desktop → дождись зелёного кита. Если программа его не видит — перезапусти ПК.
3. **Включить SearXNG**. Первый раз качает образ.
4. **Открыть SearXNG** — в браузере должен открыться поиск.
5. **Установка** — Node.js, OpenCode, Python 3.12 и каталог MCP. Поиск и фильтр справа. Добавь нужные серверы.
6. **Установить DeepSeek** — XNGPad сам развернёт мост, поставит зависимости и откроет браузер для входа (Chromium ~150 МБ, 1–3 минуты). Войди в аккаунт DeepSeek в открывшемся окне — после входа мост запустится, а провайдер `deepseek-free` появится в OpenCode. Кнопка **Войти в DeepSeek** обновляет сессию (останавливает мост на время входа; если окно закрыть без входа, можно нажать кнопку ещё раз), **Запустить/Остановить DeepSeek** управляет мостом. Если непонятно, что делать — открой **Гайд** в сайдбаре.
7. **Подключить к OpenCode**. **Запуск** сначала поднимает зависимости (Docker/SearXNG, DeepSeek-мост, нужные MCP), затем открывает OpenCode; **Рестарт** перезапускает его. В чате: `use searxng`.

В **Настройках** задаются прокси (включение, адрес, логин, пароль, исключения), порт DeepSeek-моста и скрытый автозапуск при входе в Windows. Прокси применяется к OpenCode, локальным и удалённым MCP, DeepSeek-мосту и фоновым задачам.

Удалённые без поиска — только уже подключённые и свой список. Остальные из Registry видны, если ввести запрос.

КОМПАС: выбери папку установки (или `Bin`, где лежит `kStudy.exe`). MCP сам откроет КОМПАС, если он закрыт.

### Выход, лимиты и телефон

- **Ротация выхода** (Настройки → «Выход и лимиты») поднимает локальный HTTP-прокси на `127.0.0.1:41987`; через него идут только OpenCode, DeepSeek-мост и MCP. Системный маршрут не меняется.
- Выходы: телефон по USB (RNDIS + ADB airplane mode), WARP в локальном SOCKS5 (`127.0.0.1:40000`), встроенный Tor Expert Bundle (`%LocalAppData%\XNGPad\tor`), свои прокси и списки прокси. При лимите провайдера sidecar меняет выход и продолжает сессию; повторы ограничены cooldown.
- **Порядок выходов** настраивается в поле «Приоритет выходов» (`phone, warp, tor, proxies`), например `warp, phone, tor, proxies` — сначала провод/WARP, телефон как резерв.
- **Параллельный провод**: галочка «Оставлять системный трафик на проводе» поднимает метрику RNDIS-адаптера (поле метрики, по умолчанию 600) при запуске выхода; телефонный сокет привязан к адаптеру через `IP_UNICAST_IF`, поэтому Windows и остальные программы идут по проводу, а OpenCode/OwnApi — через телефон. Нужны права администратора.
- **Счётчик и лимит трафика телефона**: байты считаются по дням в `egress-state/state.json`, показываются в карточке выхода. Дневной лимит в МБ: 80% — предупреждение, 100% — ротация уводит с телефона, если есть другой выход. `0` — без лимита.
- **Надёжность**: watchdog (поле «Проверка связи, с», по умолчанию 60, `0` — выкл) проверяет текущий выход и после двух сбоев переключает на следующий; при старте, если выход не подтвердился, тоже выполняется failover. Ротации защищены от одновременного запуска. Проверено: при отключении мобильных данных трафик за ~12 с ушёл на резервный выход (провод), после возврата данных — обратно на телефон.

### Как отключить

- **Выключить SearXNG** — останавливает контейнер `xngpad-searxng`.
- **Стоп** — закрывает OpenCode.
- В **Настройках**: отключить SearXNG от OpenCode (только `mcp.searxng`), открыть папку конфига, показать лог контейнера.
- В каталоге MCP у каждого сервера есть **Убрать**.

Перед записью `opencode.json` делается бэкап `opencode.json.bak-xngpad-…`. Секреты в лог не пишутся.

Настройки: `%AppData%\XNGPad\settings.json`.

### Сборка

Нужен .NET 10 SDK.

```bat
dotnet test
dotnet publish XNGPad.App\XNGPad.App.csproj -c Release -r win-x64 --self-contained true /p:PublishSingleFile=true /p:IncludeNativeLibrariesForSelfExtract=true
```

Готовый файл: `XNGPad.App\bin\Release\net10.0-windows\win-x64\publish\XNGPad.exe`.

---

## EN

### What it is

XNGPad is not a search engine. It:

- checks Docker Desktop and starts SearXNG at `http://127.0.0.1:8888`
- can install Node.js, Docker Desktop, OpenCode, and Python 3.12
- installs Python 3.12 into `%LOCALAPPDATA%\XNGPad\runtime\python312` in isolation: PATH, `.py` association, and the system Python stay untouched
- deploys the DeepSeek bridge (DeepSeek-Api-Free / OwnApi) with no manual Python work: virtual environment, dependencies, browser, browser sign-in, and the `deepseek-free` provider in OpenCode (`deepseek-chat`, `deepseek-think`, `deepseek-search`, `deepseek-think-search`). Sources come from `OwnApiSourceDir` in `settings.json` or a known folder, otherwise they are copied into `%LOCALAPPDATA%\XNGPad\ownapi`
- starts OpenCode dependencies before launch: OwnApi when the provider is configured, Docker and SearXNG when `searxng`/`docker-mcp` MCPs are enabled, plus KOMPAS, Mathcad, MATLAB, Mermaid, Node.js, and Python for Office MCPs
- routes components, MCPs, OpenCode, and the remote MCP proxy through the configured proxy (`http://` or `socks5://`, credentials, bypass list)
- sets hidden logon autostart through Windows Task Scheduler for the current user: DeepSeek bridge, Docker + SearXNG, OpenCode with dependencies (no console window)
- writes MCP entries into `%USERPROFILE%\.config\opencode\opencode.json`
- loads the [MCP Registry](https://registry.modelcontextprotocol.io/) plus a built-in list
- in **Install**, one list and a filter: all, added, available, hidden, used, needs key, no key, npx, remote
- sends remote MCPs through a local proxy so OpenCode accepts their schemas
- for KOMPAS-3D, asks for the invite and the folder that contains `kStudy.exe`, then starts KOMPAS itself
- Telegram, KOMPAS, Office, Elasticsearch, and UFP have a step-by-step guide on the card. Telegram is installed through a local launcher: your own api_id, browser sign-in, the code in the Telegram app, QR as a fallback
- asks for API tokens in a small window and writes them into the OpenCode config
- MATLAB MCP is installed into an existing MATLAB. XNGPad does not download MATLAB itself
- Mathcad Prime 12 MCP opens worksheets through the built-in COM API
- Mermaid is installed by the pad, without the broken `npx` step: the server and the diagram browser
- custom title bar painted in the sidebar colour with its own minimize/maximize/close buttons
- built-in **Guide** (sidebar, install window, and Settings): first run, installation, DeepSeek, SearXNG, exits and limits, phone, troubleshooting, and where logs/settings live
- **Install** window redesigned: the top shows only missing core components (Node.js, Docker, OpenCode, DeepSeek) as compact one-line chips with an **Install** button; installed components and redundant status badges no longer take space
- MCP catalogue is one clear row per server: name, description, green dot and "connected" for installed ones, and a single **Install** or **Remove** button on the right; **Details**, **Token**, **Hide** are small links in the same row
- catalogue tabs: **All**, **Installed**, **No key needed**, **Hidden**; search covers name, id and description, and installed servers always come first
- OpenCode is detected from the desktop app (`opencode-cli.exe` in `%LocalAppData%\Programs\@opencode-aidesktop`), not only from npm/PATH, so the install button no longer appears when OpenCode is already installed
- the background-install progress card and **Check again** button are kept
- in **Settings**: labels are no longer clipped, every section has a short explanation, and Tor/WARP/phone/proxy-list fine-tuning is folded under **Advanced**
- a **Limit bypass** card on the home page shows the current exit and IP, Tor bootstrap, IP rotation log, guard events and has **Rotate IP**, **Check IP**, **Refresh** buttons
- bypass presets: **WARP only**, **WARP + Tor**, **Phone + WARP**; the phone exit is off by default
- the guard recognises more limit messages (RU/EN/ZH: usage limit, quota exceeded, too many requests, HTTP 429, RESOURCE_EXHAUSTED), skips an unbootstrapped Tor without wasting an attempt, continues the session with the same model from `opencode.json` and is protected against duplicates and loops
- OpenCode is never started twice; **Restart OpenCode with proxy** brings up egress and applies the proxy; Settings now have a **Repair MCP** button and a Rune/OpenCode autostart toggle
- DeepSeek sign-in retries on failure with a clear error, a crashed OwnApi bridge restarts automatically, and 429 retries go through another profile/exit
- XNGPad and egress logs rotate at a size limit, tokens and passwords are masked in logs, and the portable build checks GitHub for a new release, downloads `XNGPad.exe` and installs it on the next launch
- DeepSeek sign-in opens the browser with the OwnApi profile and stops the bridge while signing in; closing the browser without signing in ends the wait with an error immediately
- UI in Russian and English; Registry descriptions are translated when the UI is Russian

It does not bundle Docker and will not install it silently. SearXNG binds to localhost only.

- 1.6.0: bypass starts automatically with XNGPad; the Bypass card shows the auto-continue model, preferred exit, hourly rotations and per-exit stats
- 1.6.0: manual exit choice (auto / WARP / Tor / proxies) right from the card; scheduled rotation and hourly rotation limit
- 1.6.0: auto-continue model and agent selection; clearing stale guard events
- 1.6.0: real MCP handshake health check (ok / not responding / failed) with the "Check MCP" button
- 1.6.0: manual update check, SHA-256 verification and rollback if the new build fails to start
- 1.6.0: one-click diagnostics (ports, components, bypass, MCP, log tails without secrets)
- 1.6.0: Windows notifications about IP changes, limits and updates; DPAPI-encrypted settings export/import and profiles

### How to use

1. Download `XNGPad.exe` from [Releases](https://github.com/TeriaGroup/XNGPad/releases) (self-contained, no .NET install).
2. **Download Docker**, install Docker Desktop, wait for the green whale. Restart the PC if XNGPad still cannot see it.
3. **Enable SearXNG**. The first run may pull the image.
4. **Open SearXNG** — search should open in the browser.
5. **Install** - Node.js, OpenCode, Python 3.12, and the MCP catalog. Search box, filter on the right. Add the servers you need.
6. **Install DeepSeek** - XNGPad deploys the bridge, installs dependencies (Chromium ~150 MB, 1-3 minutes), and opens a browser sign-in window. Sign in to DeepSeek in that window: the bridge then starts and the `deepseek-free` provider appears in OpenCode. **Sign in to DeepSeek** refreshes the session (the bridge stops while signing in; if you close the window without signing in, click the button again); **Start/Stop DeepSeek** controls the bridge. If unsure what to do, open the **Guide** in the sidebar.
7. **Connect to OpenCode**. **Start** brings up dependencies first (Docker/SearXNG, DeepSeek bridge, required MCPs), then launches OpenCode; **Restart** relaunches it. In chat: `use searxng`.

**Settings** contains the proxy (enable, URL, username, password, bypass), DeepSeek bridge port, and hidden logon autostart. The proxy is applied to OpenCode, local and remote MCPs, the DeepSeek bridge, and background tasks.

Remote without a search shows only connected servers and the built-in list. Other Registry remotes appear when you type a query.

KOMPAS: pick the install folder (or `Bin`, where `kStudy.exe` lives). The MCP starts KOMPAS if it is not already open.

### Exit and limits

- **Egress rotator** (Settings → «Выход и лимиты») runs a local HTTP proxy on `127.0.0.1:41987`; only OpenCode, the DeepSeek bridge and MCP traffic go through it. The system route is not changed.
- Free exits: WARP in local proxy mode (`127.0.0.1:40000`), bundled Tor Expert Bundle (`%LocalAppData%\XNGPad\tor`, used when a Tor SOCKS address is set), a USB-tethered phone (mobile IP), custom proxies and proxy lists. On an OpenCode provider limit the sidecar rotates the exit and continues the session; retries are limited by a cooldown.
- Phone exit: connect the phone as a USB modem (RNDIS tethering) and enable USB debugging. The sidecar detects the RNDIS adapter and `adb.exe`, binds exit sockets to the phone adapter address (Windows `IP_UNICAST_IF`), and rotates the carrier IP by toggling airplane mode via ADB (`cmd connectivity airplane-mode enable/disable`, offline 5 s by default). No root required. ADB serial and adapter IP are optional overrides in Settings.
- Phone traffic counter and limit: the sidecar counts bytes relayed while the phone exit is active, persists them per day in `egress-state/state.json`, and shows them in the egress card (refreshed every 5 s). Set a daily limit in MB in Settings: at 80% a warning appears, at 100% rotation is triggered and the phone exit is skipped when another exit is available. Limit 0 disables the cap.
- Parallel wired internet: configurable. «Exit priority» (`phone, warp, tor, proxies`) sets which exit is tried first. «Keep system traffic on wired internet» raises the RNDIS interface metric (configurable, default 600) on start; the phone exit is bound to the RNDIS interface only, so Windows and other applications use the wire while the phone exit stays on mobile data. Requires administrator rights. WARP follows the system route, so with a cable connected it also uses the wire.
- Reliability: the sidecar has a health watchdog (`Health check, s`, default 60, `0` disables) that rotates after two consecutive failures of the current exit, performs failover at startup when the first exit does not verify, and guards rotations with a lock. Tested live: with mobile data cut, traffic moved to the fallback exit (wired) in about 12 s and returned to the phone after data was restored.
- Tor is started only while XNGPad is running and only when a Tor SOCKS address is configured; it goes out through WARP when WARP proxy is set. Set `127.0.0.1:9050` in the Tor field to use it.
- DeepSeek-Api-Free source is embedded into `XNGPad.Core\OwnApi` (without `.env`, cookies, browser profiles or data) and deployed to `%LocalAppData%\XNGPad\ownapi` on install.

### How to turn it off

- **Выключить всё** (sidebar) stops the egress sidecar, disconnects WARP from proxy mode, stops the Tor process, stops the DeepSeek bridge and the `xngpad-searxng` container. The phone is not modified: only the USB tethering link stays as the OS configured it.
- Closing the XNGPad window performs the same shutdown before the process exits; no XNGPad component keeps running in the background.
- **Disable SearXNG** - stops the `xngpad-searxng` container.
- **Stop** - closes OpenCode.
- In **Settings**: disconnect SearXNG from OpenCode (only `mcp.searxng`), open the config folder, show the container log.
- Each MCP card has **Remove**.

A backup `opencode.json.bak-xngpad-…` is created before writing. Secrets are not logged.

Settings: `%AppData%\XNGPad\settings.json`.

### Build

Requires the .NET 10 SDK.

```bat
dotnet test
dotnet publish XNGPad.App\XNGPad.App.csproj -c Release -r win-x64 --self-contained true /p:PublishSingleFile=true /p:IncludeNativeLibrariesForSelfExtract=true
```

Output: `XNGPad.App\bin\Release\net10.0-windows\win-x64\publish\XNGPad.exe`.

Portable build: `XNGPad.exe` is a self-contained single file (no .NET install, no installer). Release assets include the bare `XNGPad.exe` and `XNGPad-portable-1.6.0.zip` (the same exe plus README). Settings stay in `%AppData%\XNGPad\settings.json`; runtime files are unpacked under `%LocalAppData%\XNGPad`.
