# План: разделение сервер/клиент, per-client node key (идентичность), клиенты только через Web UI, контейнеризация сервера

> **Статус (2026-09-19): план реализован; R8 (legacy-совместимость) СНЕСЕН последующей задачей.**
> Legacy-путь полностью удалён: `Register.Network` обязателен (register без него — reject
> «legacy client — import a fresh config from the server web ui»), per-client запись в `clients.json`
> требуется на **каждой** сети (включая `default`), MAC — только network-bound
> `HMAC-SHA256(psk, "network|nodeId|pubKey")`, конфиг клиента обязан нести
> `nodeKeyHex`/`clientId`/`network` (старая форма падает в `ClientConfig.Parse`), локальные
> keypair'ы (`~/.config/idnet/key.json`, `key.json` в Android-песочнице) и `scripts/join-mesh.sh`
> удалены. Встроенный exit-node авторегистрируется через `ClientStore.EnsureClient` (default-сеть).
> Всё остальное в плане (T1–T10) в силе.

## Базовое состояние

Что уже есть (по коду, не менять без необходимости):

- **Один бинарь `idnet`** (`src/IdNet.Cli/Program.cs`) на обе роли: `serve`
  (coordination+relay+web+dns+exit-node), `init`, `gen-config`, `up`, `cleanup-routing`.
- **PSK = на сеть, общий**: используется и для membership MAC (`Membership.ComputeMacForNetwork`,
  `src/IdNet.Core/Control.cs:112`), и для stealth-ключей (TCP — `ControlCryptoStream.cs:23`,
  UDP — `MeshNode.cs:84`, сервер пробует бокс каждой сети — `CoordinationServer.cs:119,374`).
- **Web UI уже встроен** (`serve --web`, `src/IdNet.Cli/Web/WebServer.cs`): CRUD сетей, таблица
  устройств, «Add device» (invite = конфиг с PSK **сети**), SSE `/api/events`. Auth: admin-токен
  печатается один раз при старте или задаётся `--web-token` / env `IDNET_WEB_TOKEN`,
  `Authorization: Bearer <токен>` (SSE — `?token=`), bind по умолчанию 127.0.0.1.
- **`networks.json`** (`NetworkStore`, `src/IdNet.Core/NetworkStore.cs`): только сети
  (id/name/pskHex/subnet), записей о клиентах нет; атомарная запись tmp+move.
- **Один Docker-образ на обе роли** (`Dockerfile`, `compose.yaml` — профили server/exit/node).
- **Android** (`src/IdNet.Droid`): профиль = host+порты+общий PSK; ключевая пара генерируется
  локально (`IdNetVpnService.cs:92`), импорт конфига — вставка JSON/QR.

## Цель

- **Два артефакта**: `idnet-server` (сервер: coordination+relay+web+dns+exit-node) и
  `idnet` (клиент: `up`, Linux; APK для Android). Сервер распространяется как standalone-бинарь
  **и** как контейнерный образ (контейнер — опциональная форма деплоя, не единственная).
- **Клиенты добавляются только через Web UI**: «Add device» создаёт запись в JSON-файле
  (`clients.json`) и генерирует файл конфигурации клиента. CLI-команда `gen-config` убирается.
- **У каждого клиента свой X25519 node key** (его идентичность), генерирует сервер. Авторизация
  и stealth — по **общему PSK сети** (как и раньше). Конфиг-файл клиента содержит приватный node
  key + PSK сети + параметры подключения.
- **Web UI auth**: код (admin-токен) печатается один раз при старте процесса или задаётся
  env-переменной на старте; без него API недоступен.
- Сторонний трафик сервер продолжает не расшифровывать (relay — verbatim).

## Требования

1. **R1 — Роли.** Два независимых бинарных артефакта: сервер и клиент. Сервер собирается в
   standalone-бинарь и в контейнерный образ (docker/podman). Клиент: Linux-бинарь и Android APK.
2. **R2 — Web UI.** Встроенный в сервер: сети (как сейчас) + **клиенты**: добавить / список /
   отозвать; live-статус устройств (SSE, как сейчас); при добавлении — генерация конфига
   (копировать JSON / скачать файл / QR для Android).
3. **R3 — Auth Web UI.** Admin-код печатается **один раз при старте** (в лог); либо задаётся
   при старте env `IDNET_WEB_TOKEN`. Все запросы API — `Authorization: Bearer <код>`
   (SSE — `?token=`, как сейчас). 401 без кода. Код не хранится в UI; потерялся — перезапуск
   процесса (опять напечатается) либо зафиксировать env.
4. **R4 — Только Web UI.** Новые клиенты создаются исключительно через Web UI.
   `idnet gen-config` удаляется из CLI (операторам — через UI).
5. **R5 — Per-client node key.** Каждый клиент: собственная X25519 пара (его идентичность),
   генерируется сервером при «Add device». Авторизация + stealth — общий PSK сети. Запись
   (clientId/name/network/nodeIdHex/pubKeyHex/createdAtUtc/revoked — **без PSK**) хранится в
   JSON-файле `clients.json` (тот же data-каталог, что `networks.json`; атомарная запись tmp+move,
   без БД).
6. **R6 — Конфиг клиента.** Клиент (Linux и Android) подключается по сгенерированному файлу
   конфигурации: server, tcp/udp-порты, network, name, clientId, **nodeKey** (приватный ключ —
   идентичность), **pskHex (PSK сети — авторизация + stealth)**, stealth, dns. Linux —
   `idnet up --config FILE`; Android — импорт того же JSON (вставка/QR).
7. **R7 — Отзыв.** «Revoke» в UI: сервер отклоняет (re)регистрацию этого клиента и роняет
   живую сессию. Конфиг-файл отозванного клиента больше не валиден.
 8. **R8 — Совместимость. [СНЕСЁН 2026-09-19 — legacy-путь удалён]** Изначально: wire-протокол
    не меняется, старые клиенты (локальный ключ + общий PSK) работают по legacy-пути, старые
    конфиги без `nodeKeyHex` поддерживаются. Итог: `Network` в `Register` стал обязательным,
    запись в `clients.json` обязательна на каждой сети, старая форма конфига отклоняется,
    локальные keypair'ы удалены (см. статус в начале документа).
9. **R9 — Контейнер сервера.** non-root, volume для данных (networks.json, clients.json),
   порты 7443/tcp+udp; web-порт по умолчанию не публикуется наружу (127.0.0.1 / туннель);
   healthcheck; env-конфигурация.

## Ключевые решения (принято в этом плане)

- **D1. Ключи генерирует сервер** (в «Add device»), а не клиент (`init`). Конфиг-файл —
  единственный артефакт, который админ передаёт клиенту. `init` остаётся только для legacy
  (локальный ключ + общий PSK default-сети) с предупреждением.
  Альтернатива (клиент генерирует ключ, админ вводит nodeId/pubkey в UI) отвергнута: двухэтапная
  процедура, два артефакта (ключ + PSK).
- **D2. Протокол не меняется; MAC — по PSК СЕТИ.** MAC считается по той же формуле
  `HMAC-SHA256(psk, "network|nodeId|pubKey")` — ключ тот же, что и раньше: **PSK сети**. Сервер
  находит запись клиента по `(network, nodeIdHex)` в `clients.json`, проверяет revoked и совпадение
  pubkey, а MAC — по PSK сети. Клиент считает network-bound MAC с PSK сети из конфига — для него
  ничего не меняется, кроме источника ключа (nodeKeyHex вместо локального key.json).
- **D3. Stealth — per-network (общий PSK сети), не per-client.** Решение пересмотрено по факту
  (E2E T9): per-client UDP-stealth ломает peer-to-peer — приёмник не может открыть даграмму,
  запечатанную уникальным ключом отправителя. Поэтому stealth-ключи выводятся из **общего PSK
  сети**, как до сплита: сервер держит один StealthBox на сеть (UDP-перебор боксов сетей —
  `CoordinationServer.cs`; TCP: `ControlCryptoStream.ForServer` со списком PSK сетей —
  `ControlCryptoStream.cs:33`). Все клиенты одной сети делят PSK → peer-to-peer работает.
  Relay остаётся verbatim. Стоимость: O(сетей) AEAD-попыток на UDP-пакет (как раньше).
  Пер-client секрет — только node key (идентичность); отзыв — per-nodeId (запись).
- **D4. Конфиг-файл = учётные данные** (внутри приватный ключ). Требования как к паролю:
  не логировать, не кэшировать в прокси, передавать по приватному каналу; в UI — предупреждение.
  На Android хранится в app-private storage (как сейчас профиль).
- **D5. Web UI по умолчанию на 127.0.0.1** (как сейчас). Доступ снаружи — туннель/SSH-порт-форвард
  или сознательный `--web-host 0.0.0.0`; тогда код — единственный барьер (как сейчас, R3).
- **D6. Формат токена не меняется** (32 hex-символа). В контейнере код попадает в `docker logs`
  — допустимо (доступ к логам защищён), рекомендуется фиксировать `IDNET_WEB_TOKEN` env.

## Минимальная спецификация

### 1. Хранение — `clients.json` (рядом с `networks.json` в data-каталоге)

```json
{
  "clients": [
    {
      "clientId": "c-9f2b7c",
      "name": "office-phone",
      "network": "default",
      "nodeIdHex": "9f2b…(32 hex)",
      "pubKeyHex": "…(64 hex)",
      "createdAtUtc": "2026-09-17T04:40:00Z",
      "revoked": false
    }
  ]
}
```

- `clientId` — `c-` + 6 случайных hex (уникально, стабильно).
- `name` — `NetworkInfo.IsSafeLabel`, 1..32, **уникален в пределах сети** (case-insensitive;
  дубль → 409). Имя становится DNS-меткой `<name>.<network>.idnet` (как сейчас для invite).
- `nodeIdHex`/`pubKeyHex` — серверная X25519 пара (nodeId = 16 первых байт SHA-256(pubkey),
  как у всех нод). Это per-client идентичность.
- В записи **нет PSK**: PSK сети общий, живёт в `networks.json` и в конфиге клиента.
  Приватная половина node key в записи тоже не хранится (только pubkey/nodeId) — она существует
  единственный раз в конфиге клиента.
- `revoked: true` — клиент отозван (запись не удаляется: аудит + повторное добавление с тем же
  именем возможно после «удаления» записи).
- Запись: та же механика, что `NetworkStore.PersistLocked` (tmp + `File.Move` overwrite).

### 2. Файл конфигурации клиента (`ClientConfig`, `src/IdNet.Core/ClientConfig.cs`)

Новые поля (жирным); остальное как сейчас:

```json
{
  "server": "vps.example.com",
  "tcpPort": 7443,
  "udpPort": 7443,
  "network": "default",
  "name": "office-phone",
  "clientId": "c-9f2b7c",
  "nodeKeyHex": "<X25519 private key, 32 байта, hex>",
  "pskHex": "<PSK сети, 32 байта, hex>",
  "stealth": false,
  "dns": null
}
```

- `nodeKeyHex` — **присутствует** = ключ берётся из файла (`init`/`key.json` не нужен).
  **Отсутствует** = legacy: локальный ключ (`~/.config/idnet/key.json`).
- `pskHex` — PSK сети (общий для всех её клиентов): ключ авторизации (MAC) и stealth. Тот же, что
  в `networks.json` для этой сети; в новых и legacy-конфигах семантика одна.
- Файл компактный (одна строка — для вставки в Android / QR), `Parse` игнорирует неизвестные
  поля (старые клиенты читают новые файлы и наоборот).

### 3. Протокол — изменений wire нет

Кадры те же. Меняется **только серверная проверка** в `CoordinationServer.OnRegister`
(`src/IdNet.Core/CoordinationServer.cs:210`):

1. `netId = reg.Network ?? "default"`.
2. Ищем запись: `client = clients[(netId, reg.NodeIdHex)]`.
3. Если запись найдена:
    - `revoked` → reject `client revoked (c-…)`;
    - `pubKeyHex != reg.PubKeyHex` → reject `key mismatch for client c-…`;
    - иначе MAC по **PSK сети**: `Membership.VerifyMacForNetwork(net.Psk, netId, nodeId, pubKey, provided)`
      (конфиг записи содержит ровно этот PSK, поэтому MAC сходится).
4. Если записи нет:
   - `netId == "default"` → **legacy-путь** как сейчас (общий PSK сети, legacy/
     network-bound MAC) — старые клиенты продолжают работать;
   - иначе → reject `unknown client for network '…' — add it via the web ui`.
5. Остальное (leases, IP, broadcast, presence) — без изменений.

Отзыв (R7): при `RevokeClient` сервер: помечает запись, выкидывает живого члена
(`RemoveMember` + `PeerLeft` broadcast). Следующая регистрация отклоняется по п.3
(запись `revoked`). Пер-client stealth-бокс нет (stealth — per-network, D3), поэтому отзывать
ключ не нужно.

Stealth (D3): **per-network** — сервер держит один StealthBox на сеть (из общего PSK), как до
сплита: UDP перебирает боксы сетей (`Wire.TryParseAny`), TCP — `ControlCryptoStream.ForServer`
со списком PSK сетей. UDP-ответ `WhoAmIResp` остаётся plaintext (клиент пробует plain первым),
relay — verbatim (`RelayTo`). Пересборка боксов при создании/отзыве клиента не требуется.

### 4. Web API (контракт — `knowledge-base/web-api-contract.md`; auth — без изменений, R3)

| endpoint | метод | ответ |
|---|---|---|
| `POST /api/networks/{id}/clients` | `IClientAdmin.CreateClient(netId, name, stealth, dns, serverHost)` | `201` + **ClientConfig JSON** (единственный раз; UI: copy / download / QR). Ошибки: 400 (плохое имя), 404 (сеть), 409 (имя занято), 401 |
| `GET /api/networks/{id}/clients` | `IClientAdmin.ListClients(netId)` + live presence из `INetworkRegistry` | `200` + `{ "clients": [ { "clientId", "name", "online", "overlayIp", "lastSeenUtc", "createdAtUtc", "revoked", "clientVersion" } ] }` — **без секретов** |
| `DELETE /api/networks/{id}/clients/{clientId}` | `IClientAdmin.RevokeClient(netId, clientId)` | `204`; отзыв + отключение живой сессии (см. п.3) |

- `POST /api/networks/{id}/invite` — **удаляется** (заменён `POST /clients`; внешних
  потребителей нет, UI единственная сторона).
- SSE `/api/events` — без изменений (presence).
- `IClientAdmin` — новый интерфейс в `src/IdNet.Core/Registry.cs` (рядом с `INetworkAdmin`),
  реализация `ClientStore` (`src/IdNet.Core/ClientStore.cs`), в `InMemoryNetworkRegistry` —
  mock для параллельной разработки фронтенда (как было в T0 предыдущего плана).

### 5. CLI

```
idnet-server [--tcp P] [--udp P] [--data DIR]
             [--web [P]] [--web-host H] [--web-token T]
             [--psk-hex H | --psk-file F]        # legacy: общий PSK default-сети (старые клиенты)
             [--networks PATH]                   # legacy: явный путь (иначе <data>/networks.json)
             [--dns | --dns-port P] [--exit-node [--gateway-key PATH]] [--verbose]

   env (контейнер): IDNET_TCP_PORT, IDNET_UDP_PORT (7443), IDNET_DATA_DIR (/data),
   IDNET_PSK_FILE / IDNET_PSK_HEX, IDNET_WEB (0/1), IDNET_WEB_PORT (8787), IDNET_WEB_HOST,
   IDNET_WEB_TOKEN, IDNET_DNS_PORT, IDNET_EXIT_NODE (0/1), IDNET_GATEWAY_KEY, IDNET_VERBOSE

idnet up     --config FILE [--server H] [--tcp-port P] [--udp-port P] [--key PATH]
             [--as-gateway] [--full-tunnel] [--stealth] [--dns IP …] [--network ID] [--verbose]
   ключ: nodeKeyHex из конфига; без него — legacy --key/IDNET_PSK_*/key.json (с предупреждением)
idnet init   [--key PATH]        # legacy, печатает warning: новые клиенты создаются в web ui
idnet cleanup-routing
```

- `gen-config` — **удаляется** (R4).
- Data-каталог по умолчанию: бинарь — `/var/lib/idnet` (иначе `./data`), контейнер — `/data`.
  Внутри: `networks.json` + `clients.json`.
- При старте сервер печатает (как сейчас): порты, сети, и `web ui: http://host:8787  admin code: <код>`.

### 6. Контейнер сервера

```dockerfile
# Dockerfile.server — только роль сервера (без TUN/iptables, если не exit-node)
FROM mcr.microsoft.com/dotnet/runtime:10.0
COPY --from=build /app/publish ./idnet-server
USER 1000
VOLUME /data
EXPOSE 7443/tcp 7443/udp 8787/tcp
HEALTHCHECK CMD … (TCP :7443)
ENTRYPOINT ["/app/idnet-server"]
```

```yaml
# compose.yaml — профиль server (упрощённый): нет PSK-монтирования по умолчанию
server:
  profiles: ["server"]
  image: idnet-server:${IDNET_IMAGE_TAG:-latest}
  environment:
    IDNET_WEB_TOKEN: ${IDNET_WEB_TOKEN:-}        # пусто -> напечатается в лог
  volumes:
    - idnet-data:/data
  ports:
    - "${IDNET_TCP_PORT:-7443}:7443/tcp"
    - "${IDNET_UDP_PORT:-7443}:7443/udp"
    # 8787 наружу — только сознательно:
    # - "${IDNET_WEB_PORT:-8787}:8787/tcp"
  restart: unless-stopped
```

- Exit-node в контейнере — как сейчас (host network + TUN + NET_ADMIN), отдельный профиль.
- Старый много-ролевой образ (клиент в контейнере) **остаётся** — `Dockerfile` + профиль `node`.
- `scripts/container.sh` получает подкоманду для серверного образа.

## Декомпозиция на параллельные задачи

Формат как в прошлом плане (WEB_UI_PLAN): треки + T-номера; «зависит от» = жёсткий порядок,
внутри волны задачи **независимы и выполняются параллельно**. Контрактные артефакты (T1) —
точки синхронизации: меняются синхронно в трёх местах (C# интерфейсы, web-api-contract.md,
contract-тесты).

### Трек A — per-client ключи (Core/сервер)

- **T1. Контракт + хранилище.** (зависимостей нет; фундамент)
  - `Registry.cs`: `IClientAdmin` (CreateClient/ListClients/RevokeClient), view-model
    `ClientRecord` (без секретов); `InMemoryNetworkRegistry` — mock клиентов.
  - `ClientStore.cs`: `clients.json` (формат из spec, **без PSK**), атомарная запись, lock,
    валидация (уникальность id/имени в сети, hex-форматы), `CreateClient` генерирует nodeKey
    и штампует в конфиг PSK сети (решение по `networkPsk`-делегату).
  - `ClientConfig.cs`: поля `nodeKeyHex`, `clientId`; `Parse` валидирует новые поля.
  - `web-api-contract.md`: секция clients (формы из spec).
  - Тесты: `ClientStoreTests.cs` + расширения `RegistryContractTests.cs`.
- **T2. Регистрация по per-client ключу.** (зависит от: T1)
  - `CoordinationServer.OnRegister`: lookup `(netId, nodeId)`, проверки из spec п.3, новые
    reject-причины; отзыв → `RemoveMember` + broadcast.
  - Legacy-путь (default-сеть, нет записи) — не тронут.
  - Тесты: `PerClientKeyTests.cs` (control-level): запись найдена/не найдена/revoked/
    pubkey-mismatch; legacy-клиент default-сети проходит; изоляция сетей сохранена.
- **T3. Stealth (per-network).** (зависит от: T1; параллельно T2)
  - **Пересмотрено (решение пользователя, по факту E2E T9):** per-client stealth-боксы
    реализованы и протестированы, но **отменены** — unique per-client PSK ломает peer-to-peer
    (приёмник не открывает даграмму отправителя). Stealth остался **per-network**: один
    StealthBox на сеть из общего PSK (UDP `_udpBoxes`, TCP `ControlCryptoStream.ForServer` со
    списком PSK сетей) — как до сплита. Peer-to-peer работает, т.к. все клиенты сети делят PSK.
  - Клиент — без изменений (PSK сети из конфига + nodeKey).
  - Тесты: покрываются StealthSoakTests (per-network) + T9 (два клиента со stealth пингуют друг
    друга через relay/direct).

### Трек B — разделение бинарей и контейнер

- **T4. Разделение проектов.** (зависимостей нет; структурный, без смены поведения)
  - `src/IdNet.Cli` → `src/IdNet.Server` (serve + `Web/` + dns + exit-node, env-конфиг из spec)
    и `src/IdNet.Client` (`up`/`init`/`cleanup-routing`; `gen-config` удалён).
  - `IdNet.slnx`; `scripts/build.sh` → `artifacts/idnet-server` + `artifacts/idnet`;
    обновление `run-server.sh`, `join-mesh.sh`, `install-service.sh`; `Dockerfile` —
    только клиентская роль (сервер — T5).
  - Критерий: `dotnet build` + все существующие тесты зелёные, поведение CLI то же (кроме gen-config).
- **T5. Контейнер сервера.** (зависит от: T4)
  - `Dockerfile.server` (non-root, /data, healthcheck), `compose.yaml` (профиль server по spec),
    `scripts/container.sh`, `.dockerignore`.
  - Проверка: `docker compose --profile server up`, UI из хоста через 127.0.0.1:8787,
    код в `docker logs`, данные переживают рестарт (volume).

### Трек C — Web UI и Android

- **T6. REST для клиентов.** (зависит от: T1, T2 — после T4, в `src/IdNet.Server/Web/`)
  - `WebServer.cs`: `POST/GET/DELETE /api/networks/{id}/clients` по spec п.4; `invite`
    удалён; маппинг исключений (409 дубль имени, 404, 401).
  - Тесты: `WebApiTests.cs` (create → 201+конфиг; list без секретов; delete → 204 + отзыв).
- **T7. Фронтенд.** (зависит от: T6; **можно стартовать параллельно с T6** — против
  контракта T1 на `InMemoryNetworkRegistry`-mock, как делалось в T5 прошлого плана)
  - `Web/static/` (index.html, app.js, style.css): секция клиентов — таблица
    (name/online/IP/lastSeen/createdAt/revoked), «Add device» → имя (+stealth/dns) →
    показ конфига (copy/download/QR), «Revoke» с подтверждением; live-обновление по SSE.
- **T8. Android: конфиг с nodeKey.** (зависит от: T1 — только формат конфига)
  - `ProfileStore.cs`: поля `nodeKeyHex`, `clientId`, `network`, `name`, `stealth`, `dns`.
  - Импорт JSON (вставка/QR, как сейчас) принимает новый формат; `IdNetVpnService.cs`:
    ключ из профиля, если есть, иначе локальный (legacy). `ProfileEditActivity`: nodeKey
    не редактируется (из импорта); PSK-поле — переносится в «advanced/legacy».
  - Проверка: импорт сгенерированного сервером конфига → подключение (ручная/интеграция).

### Трек D — интеграция и документы

- **T9. End-to-end тесты.** (зависит от: T2, T3, T6)
  - Новый `tests/IdNet.Tests/ClientSplitIntegrationTests.cs` (в-процессе, как
    `IntegrationTests`): web API «Add device» → клиент с **сгенерированным конфигом**
    подключается (TUN loopback, UDP/TCP localhost) → ping между двумя клиентами;
    revoke → живая сессия рвётся, повторная регистрация отклоняется; stealth (PSK сети)
    в обе стороны; рестарт сервера → `clients.json` восстановлен, клиенты reconnect'ятся.
  - Прогнать весь существующий набор (`dotnet test -c Release`) — legacy-путь не сломан.
- **T10. Документация.** (зависит от: всего; стабильные секции можно вести с начала волны)
  - `README.md`: Layout (2 бинаря), Run — server (binary/container), Run — node,
    Web UI (add/revoke device), секция security (per-client node key + PSK сети), helper-скрипты.
  - `knowledge-base/`: `server.md` (registration по записи клиента, per-network stealth),
    `web-api-contract.md` (финальная версия), `deploy-run.md` (новый flow: контейнер →
    UI → конфиг → клиент), `containerization.md` (Dockerfile.server, volumes),
    `android-client.md` (импорт конфига), `wire-protocol.md` (явное примечание: без изменений),
    `security-and-limitations.md` (пер-устройственные ключи — roadmap-пункт «device certs»
    закрыт частично: node key per device + отзыв; сертификаты — дальше).

### Волны параллельности

| волна | задачи (параллельно) | вход |
|---|---|---|
| 1 | **T1** (контракт+store), **T4** (разделение проектов) | старт |
| 2 | **T2**, **T3** (после T1), **T5** (после T4), **T8** (после T1) | T1, T4 готовы |
| 3 | **T6** (после T2), **T7** (параллельно T6 против контракта; финальный wiring после T6) | T2 готов |
| 4 | **T9** (после T2+T3+T6), **T10** | всё выше |

Максимальная параллельность: волна 2 — 4 задачи одновременно (2 трека A, 1 B, 1 C).

### Статус выполнения

| задача | трек | зависит от | статус |
|---|---|---|---|
| T1 контракт + ClientStore | A | — | ✅ готова (2026-09-17): `IClientAdmin`/`ClientRecord`/`ClientStatus` в Registry.cs, `ClientStore.cs` (clients.json, aтомарная запись, событие ClientRevoked, server-only `FindByNodeId`), `ClientConfig.nodeKeyHex`/`clientId` + `KeyPair.FromPrivate`, тесты в `ClientStoreTests.cs`, секция clients в web-api-contract.md; весь набор зелёный. Поп. 2026-09-17: `[JsonIgnore]` на `Row.Entry` (spec-flat). **Поп. (реворк, модель B):** per-client PSK убран из записи и конфига-семантики — `CreateClient` принимает `networkPsk`-делегат и штампует в конфиг PSK сети; `ClientAdded`/`ActiveSnapshot` удалены; в clients.json больше нет `pskHex` |
| T2 регистрация per-client | A | T1 | ✅ готова (2026-09-17, **реворк модель B**): `CoordinationServer` принимает `clientLookup` (networkId,nodeIdHex→запись); `OnRegister`: запись найдена → revoked/key-mismatch/MAC **по PSK сети** (`VerifyMacForNetwork(net.Psk, …)` — конфиг записи несёт ровно его); нет записи → legacy shared-PSK **только** default-сеть, иначе `unknown client for network` (record-only). Сервер без ClientStore (legacy-деплой/тесты) — старый путь для всех сетей. Program.cs: `clientLookup: clients.FindByNodeId` + `ClientRevoked → EvictMember` (R7). Идентичность = node key; авторизация = PSK сети. `PerClientKeyTests.cs` (7 тестов) |
| T3 stealth | A | T1 | ✅ **пересобрано (реворк, модель B, 2026-09-17)**: первоначальная реализация per-client stealth-боксов (`activeClientPsks`, `_clientUdpBoxes`, `UpdateClientStealthKeys`, `StealthCandidateKeys`) **отменена** — по факту E2E (T9) unique per-client PSK ломает peer-to-peer: приёмник не может открыть даграмму, запечатанную ключом отправителя. Stealth остался **per-network** (как до сплита): один StealthBox на сеть из общего PSK — UDP `_udpBoxes` (перебор сетей), TCP `ControlCryptoStream.ForServer` со списком PSK сетей. `PerClientStealthTests.cs` удалён (покрыто StealthSoakTests + T9). Клиент не меняется. Весь набор **126** зелёный |
| T4 разделение проектов | B | — | ✅ готова (2026-09-17): `src/IdNet.Cli` → `IdNet.Server` (`idnet-server`, serve+web+dns+exit) + `IdNet.Client` (`idnet`, up/init/cleanup-routing; `gen-config` удалён); `IdNet.slnx`, `scripts/build.sh` (2 бинаря), `run-server.sh`/`join-mesh.sh`/`install-service.sh` (data-dir + web UI + `--config`), `Dockerfile` → только клиент. `dotnet build` + 114 тестов зелёные; смоук-старт сервера (admin code, 401 без токена) прогнан |
| T5 контейнер сервера | B | T4 | ✅ готова (2026-09-17): `Dockerfile.server` (aspnet-база, non-root `app`, /data volume, healthcheck TCP :7443, ENV-дефолты), `compose.yaml` (server без PSK + volume + web на 127.0.0.1 хоста; exit=root+NET_ADMIN; node=клиент), `scripts/container.sh` (build обоих образов, serve без обязательного PSK), `.dockerignore`. Сервер: no-args=serve (env-driven), PSK опционален (авто-майнт приватного). Проверено `docker run`: non-root, admin code в логах, UI на 127.0.0.1, 401 без токена, Add device→201, clients.json переживает restart, health=healthy |
| T6 REST для клиентов | C | T1, T2 | ✅ REST готова (2026-09-17, вместе с T4): `POST/GET/DELETE /api/networks/{id}/clients` в `WebServer.cs` (201+конфиг, merge presence, 404/409), `invite` удалён, `WebApiTests.cs` (4 теста) зелёные. E2E-интеграция с живой регистрацией — в T9 (после T2) |
| T7 фронтенд клиентов | C | T6 (mock: T1) | ✅ готова (2026-09-17): `Web/static/` — devices-таблица заменена на **clients-таблицу** (name/status(online\|revoked)/overlay ip/version/last seen/created + «revoke»); «+ add device» → имя + dns(опц.) + server host + stealth → POST `/clients` → диалог конфига (copy/download, one-time); «revoke» с подтверждением → DELETE `/clients/{id}`; revoked-строки зачёркнуты (`.revoked`/`.badge.rev`); live-обновление по SSE (refetch clients). Старый `/invite` + `deviceName`-тело удалены. Проверено в браузере: таблица, add→конфиг (nodeKey/psk), revoke, SSE live |
| T8 Android nodeKey | C | T1 | ✅ готова (2026-09-17): `Profile` + поля `NodeKeyHex`/`ClientId`/`Network`/`DeviceName` (только из импорта, не редактируются); `ImportFromUri` копирует их из `ClientConfig`; `ConnectionConfig` + `NodeKeyHex`/`NetworkId`/`Name`; `IdNetVpnService.ConnectAsync` — `KeyPair.FromPrivate(nodeKeyHex)`, если есть, иначе legacy `LoadOrCreate`; `MeshNode.Options` получает `NetworkId`+`Name` (register в нужную сеть под нужным DNS-лейблом); `ProfileEditActivity` — nodeKey не редактируется (примечание про per-client), PSK-поле подписано «legacy/manual», при save per-client-поля переносятся неизменными. Android-проект собирается (SDK /home/idchrono/Android). Проверка данных: новый тест `ClientConfigTests.Per_Client_Node_Key_Round_Trips_And_Rebuilds_Identity` (импорт → Parse → FromPrivate → тот же nodeId/pubkey). Живой импорт→подключение — ручной/интеграционный (нет эмулятора) |
| T9 E2E-тесты | D | T2, T3, T6 | ✅ готова (2026-09-17): `ClientSplitIntegrationTests.cs` (в-процессе, как IntegrationTests) — 3 теста: (1) два per-client конфига (node key + PSK сети из реального ClientStore) поднимают MeshNodes, оба заходят **со stealth** и пингуют друг друга через relay/direct (payload цел); (2) revoke → живая сессия рвётся, повторная регистрация отклоняется с причиной `client revoked`; (3) рестарт сервера → clients.json восстановлен, клиент reconnect'ится тем же конфигом. Сервер wired как в Program.cs (clientLookup + EvictMember). **Именно здесь выявлен** дефект per-client stealth → реворк (модель B). Весь набор **126** зелёный |
| T10 документы | D | всё | ✅ готова (2026-09-17): `README.md` переписан под пост-сплит (2 бинаря `idnet-server`/`idnet`, сервер без обязательного PSK, клиенты через Web UI → `idnet up --config`, 2 docker-образа, security: per-client node key + revoke); `knowledge-base/`: `server.md` (регистрация по записи + legacy, per-network stealth, clients.json), `deploy-run.md` (новый flow: сервер → UI → конфиг → клиент + legacy-секция), `containerization.md` (2 образа: idnet-server non-root+/data+healthcheck, idnet-клиент; профили server/exit/node), `android-client.md` (импорт конфига из Web UI — primary flow), `wire-protocol.md` (явное примечание: wire без изменений; MAC по PSK сети + per-client запись), `security-and-limitations.md` (per-device node key + revoke, PSK остаётся root-секретом), `architecture.md`/`node-agent.md`/`knowledge-base/README.md` (2 бинаря, конфиг-флоу); устаревшие комментарии/текст в Dockerfile.server, Program.cs (оба), container.sh, Droid (ProfileSettingsActivity, README) поправлены |

## Риски и ограничения

- **O(N) AEAD на UDP-пакет** (stealth-боксы). После реворка N = **количество сетей** (не
  устройств) — per-network stealth, как до сплита; для домашнего mesh пренебрежимо. (Исходный
  вариант с per-client боксами, N = устройства, отклонён: ломал peer-to-peer, см. D3/T3/T9.)
- **Приватный ключ в конфиг-файле** (D4): файл = полная идентичность устройства. Митигация:
  предупреждения в UI/docs, защита файлов на клиенте (chmod 600 при установке,
  app-private storage на Android). Взамен — возможность отзыва (R7), которой нет у общего PSK.
- **Код в `docker logs`** (D6): допустимо для MVP (доступ к хосту = доступ к данным сервера
  в любом случае); фиксация `IDNET_WEB_TOKEN` — рекомендуемый путь.
- **Токен — единственный барьер web API** (не меняется с текущего состояния): наружу —
  только через туннель/SSH-форвард или сознательный `--web-host` (D5). TLS — в roadmap
  (reverse-proxy перед контейнером).
- **Смена workflow операторов**: `gen-config`/`run-server.sh`/`join-mesh.sh` уходят или
  меняют форму (T4/T10) — в README дать миграционный блок «как было → как стало».
- **Exit-node** использует общий PSK default-сети (legacy) — не меняется в этом плане;
  per-client для встроенного gateway не нужен (он серверная часть).
