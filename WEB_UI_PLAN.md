# План: Web UI для управления idnet + мульти-сети + DNS по именам

Базовое состояние (по итогам разбора `CoordinationServer.cs`, `Control.cs`, `Program.cs`):
один PSK = одна сеть, реестр участников в памяти сервера, имена хостов уже приходят при
регистрации (`Register.Hostname`) — это база для всех четырёх фич.

## Этап 1 — Мульти-сети на одном сервере (фундамент, делать первым)

Сейчас `CoordinationServer` жёстко привязан к одному `_psk`, одному `_members` и одной подсети.

- **Модель**: сеть = `{ NetworkId, Name, PSK, подсеть }`. Сервер хранит
  `Dictionary<networkId, NetworkRegistry>`; в реестре — свои участники, свой счётчик IP,
  свои leases.
- **Wire-протокол** (`Control.cs`): в `Register` добавить поле `Network`;
  `Membership.ComputeMac` включить network id (иначе PSK одной сети пустит в другую).
  Совместимость: отсутствующий `Network` = сеть по умолчанию.
- **Изоляция**: relay/punch/broadcast фильтруют участников по своей сети (`RelayTo`,
  `OnPunchRequest`, `Broadcast`). NodeId уникален глобально (hash pubkey), так что
  достаточно поля на Member + проверки.
- **Подсети**: каждой сети — свой `/24` внутри 100.64.0.0/16 (или настраиваемый префикс),
  чтобы один хост мог крутить две сети без коллизий.
- **Хранение конфигурации сетей**: JSON-файл рядом с PSK (`networks.json`) + CRUD через
  API из этапа 2; PSK новых генерит сервер.

## Этап 2 — Web UI (встроенный в `serve`)

Отдельный бинарь не нужен — минимальный ASP.NET Core внутри `IdNet.Cli`
(`FrameworkReference Microsoft.AspNetCore.App`), флаг `--web PORT`, по умолчанию bind на
localhost.

- **API**:
  - `GET /api/networks`, `POST/PATCH/DELETE /api/networks/{id}`
  - `GET /api/networks/{id}/devices` — статус из уже готовых данных: online (по
    `LastSeenUtc` vs presenceTimeout), observed endpoint, версия клиента, gateway-флаг,
    время последнего seen.
  - `POST /api/networks/{id}/invite` — отдать конфиг устройства (переиспользовать логику
    `GenConfig`: тот же `ClientConfig` JSON + PSK сети). Это и есть «регистрация нового
    девайса» из UI: сгенерировал → скачал/открыл QR для Android.
  - SSE-поток `/api/events` на базе существующих событий `PresenceChanged` /
    `RegistrationRefused`.
- **Фронт**: один статический HTML+JS (без node-сборки, в духе «dependency-light»
  проекта): список сетей → таблица устройств с live-обновлением, кнопка «Add device».
- **Доступ**: admin-токен/пароль + bind на localhost по умолчанию; наружу — только
  осознанно.

## Этап 3 — Имена вместо IP (DNS)

Имя уже есть (`Register.Hostname`, `ClientConfig.Name`). Два варианта, рекомендован A:

- **A. Встроенный DNS-сервер** в `serve` (`--dns-port`, UDP): резолвит
  `<имя>.<сеть>.idnet` → overlay IP из реестра. Узел направляет на него resolver (в
  full-tunnel уже есть механизм `--dns`; без tunnel — указать сервер mesh-адресом).
  Санитизация имён в DNS-label, коллизии — суффикс с коротким nodeId.
- **B. Простой fallback**: сервер пушит имя→IP, узел пишет записи в `/etc/hosts` (без
  своего DNS, но требует root на каждом узле и не обновляется мгновенно).

## Этап 4 — Тесты и доки

- Интеграция: две сети на одном порту — изоляция relay/broadcast; MAC с network id
  отклоняет чужую сеть; DNS-резолв имени из реестра. Прогнать существующие
  `IntegrationTests` (рефакторинг не должен их сломать).
- Обновить README + knowledge-base (`deploy-run.md`), секцию «Security notes» про доступ
  к web UI.

## Декомпозиция на параллельные задачи

### Статус выполнения

| задача | статус |
|---|---|
| T0 контракты | ✅ готова (см. артефакты ниже) |
| T1 мульти-сети Core | ✅ готова (см. артефакты ниже) |
| T2 networks.json CRUD | ✅ готова (см. артефакты ниже) |
| T3 каркас web (serve --web) | ✅ готова (см. ниже) |
| T4 REST + SSE endpoints | ✅ готова (см. ниже) |
| T5 фронт (статика) | ✅ готова (см. ниже) |
| T6 DNS-компонент | ✅ готов (см. артефакты ниже) |
| T7 DNS-интеграция | ✅ готова (см. артефакты ниже) |
| T8 интеграция+тесты | ✅ готова (см. артефакты ниже) |
| T9 доки | ✅ готова (см. артефакты ниже) |

**Артефакты T0 — это контракт, менять его можно только синхронно во всех трёх местах:**
- `src/IdNet.Core/Registry.cs` — интерфейсы `INetworkRegistry`, `INetworkAdmin`,
  `IDeviceDirectory`; view-models `NetworkInfo`, `DeviceStatus`, `DeviceEvent`; готовый
  in-memory фейк `InMemoryNetworkRegistry` (для разработки треков B/C до готовности T1,
  семантика закреплена тестами);
- `knowledge-base/web-api-contract.md` — JSON-формы REST + SSE;
- `tests/IdNet.Tests/RegistryContractTests.cs` — исполняемая семантика контракта.

**Артефакты T1+T2 (трек A) — уже в коде, для треков B/C:**
- `src/IdNet.Core/CoordinationServer.cs` — **полностью переписан**: `Dictionary<networkId, Net>`,
  где `Net` = свои `Members`/`Leases`/`NextHost`/подсеть/stealth-снаппер. Реализует
  `INetworkRegistry` + `IDeviceDirectory` **нативно** (live-данные, не snapshot): `GetNetworks`,
  `FindNetwork`, `GetDevices`, `TryResolve`, `PresenceChanged` (DeviceEvent). Старый конструктор
  `(psk, tcp, udp, …)` сохранён — одна сеть «default», 100.64.0.0/16, legacy-аллокатор.
- **Wire-изменения** (`Control.cs`, `ControlCryptoStream.cs`): `Register.Network` (отсутствует =
  legacy default-сеть + legacy-MAC `{nodeId}|{pubKey}`; есть = network-bound MAC
  `{networkId}|{nodeId}|{pubKey}`), `Registered.Subnet` (CIDR, старые клиенты игнорируют),
  `MeshPresence`/`RegistrationRefused` получили опциональный `NetworkId`. Серверный UDP/stealth
  пробуют ключ **каждой** сети (AEAD → ложных срабатываний нет). Изоляция: relay/punch/broadcast
  не пересекают сети; дубликат nodeId между сетями отклоняется (MVP-лимит, «already registered»).
- `src/IdNet.Core/NetworkStore.cs` (новый, T2) — `INetworkAdmin` + persist `networks.json`
  (атомарный tmp+move). Сети: default (legacy PSK из аргумента, 100.64.0.0/16) + новые
  (id = slug от имени, свой рандомный PSK, подсеть 100.65.{n}.0/24). `Create` роняет
  `ArgumentException` («already exists») на дубль имени (case-insensitive) → web мапит в 409;
  `Delete("default") == false`. `CreateDeviceConfig(networkId, name, stealth, serverHost)` —
  тот же `ClientConfig` (теперь с полем `Network`), что и `gen-config`.
- Клиент: `ClientConfig.Network` (json `"network"`), `MeshNode.Options.NetworkId`,
  `MeshNode.OverlaySubnet` (из `Registered.Subnet`), network-bound MAC в Register.
  CLI: `serve --networks <file.json>`, `gen-config --network <id>`, `up --network <id>`.
- **Тесты**: `tests/IdNet.Tests/NetworkStoreTests.cs` + `tests/IdNet.Tests/MultiNetworkTests.cs`
  (18 тестов, control-level: изоляция, MAC-привязка, legacy-совместимость, directory, события).

**Трек B (web) — ГОТОВ (T3–T5), для треков C/финала:**
- `src/IdNet.Cli/Web/WebServer.cs` — ASP.NET Core (Minimal API) внутри `serve`:
  - `GET /api/networks`, `GET/PATCH/DELETE /api/networks/{id}`, `GET /api/networks/{id}/devices`,
    `POST /api/networks/{id}/invite` — ровно по `knowledge-base/web-api-contract.md`;
  - `GET /api/events` — SSE поверх `INetworkRegistry.PresenceChanged` (event `presence`,
    keepalive `: ping` 15 c, первый байт — `: connected` сразу, чтобы клиенты видели open-поток);
  - auth: `Authorization: Bearer <token>`; для SSE дополнительно `?token=` (EventSource не умеет
    заголовки) — сверка константного времени;
  - статика UI раздаётся из embedded-ресурсов (`IdNet.Cli.Web.static.*`) catch-all-маршрутом
    (в .NET 10 Kestrel не умеет sendfile из `IFileProvider` без реального пути).
- `src/IdNet.Cli/Web/static/{index.html,style.css,app.js}` — фронт без сборщика: token-gate
  (localStorage), список сетей, live-таблица устройств (SSE + рефетч 30 c), «Add device»
  (инвайт → JSON-файл/копирование), CRUD сетей; все DOM-записи через `textContent`.
- `Program.cs`: `serve --web [PORT]` (default 8787), `--web-host` (default 127.0.0.1),
  `--web-token` (default: env `IDNET_WEB_TOKEN`, иначе рандом 32 hex, печатается в консоль).
  Проводка: с `--networks` — `INetworkRegistry` = сам `CoordinationServer` (нативно, T1),
  `INetworkAdmin` = `NetworkStore`; без `--networks` — оба = `SingleNetworkRegistry`
  (CRUD-сети → `NotSupportedException` → HTTP 501, инвайты рабочие).
- `src/IdNet.Core/SingleNetworkRegistry.cs` — переходный мост legacy single-PSK сервера к
  контрактам T0. **Остался нужным**: он — admin/registry-сторона для `serve` без `--networks`
  (самый частый деплой); удалить можно, только если сделать `networks.json` обязательным.
  Точка расширения для трека C (DNS): `IDeviceDirectory.TryResolve` уже реализован.
- `INetworkAdmin.CreateDeviceConfig` получил параметр `bool stealth = false` (для «Add device»
  с tunnel-флагом) — контракт в `Registry.cs` и `web-api-contract.md` уже синхронны.
- Тесты: `tests/IdNet.Tests/LiveRegistryTests.cs` (реестр на живом control-протоколе, без TUN)
  и `tests/IdNet.Tests/WebApiTests.cs` (REST/SSE по контракту на `InMemoryNetworkRegistry` +
  stub-админе). Свит зелёный (83/83; см. env-fail ниже). UI прогнан в браузере: token-gate,
  live-узел, инвайт, 501/409/404-пути.
- Известный env-fail в тест-свите (НЕ регрессия): `Node_Auto_Reconnects_After_Server_Restart`
  падает, если на хосте уже запущен idnet на фикс-портах (TCP 17443).

**Трек C (DNS) — ГОТОВ (T6–T7), для финала:**
- `src/IdNet.Core/DnsServer.cs` (новый) — `DnsServer` (UDP, зона `idnet.`) + `DnsWire`
  (минимальный DNS-кодек: query/response, A-ответы с 0xC00C-компрессией имени). Сервит
  `IDeviceDirectory` (живой `CoordinationServer` или `InMemoryNetworkRegistry` в тестах).
  Семантика: `<имя…>.<сеть>.idnet` — последнее label до зоны = network id, всё перед ним =
  имя (может быть с точками); оба стороны матчат через один нормализатор
  `DnsServer.NormalizeName` (lowercase, не-alnum → `-`, ≤ 63). A → overlay IP (TTL 5 c),
  AAAA/прочие → NOERROR без записей (IPv4-only), неизвестное имя/сеть → NXDOMAIN,
  чужая зона → **REFUSED** (resolver-стек упадёт на следующий nameserver; форвардинга в MVP нет).
- **Имя = DNS-лейбл, сквозно**: зарегистрированный hostname санитизируется в
  `Member.DirectoryName` при первом регистре (stable через reconnect, как IP-lease);
  **коллизия в сети → суффикс `name-<nodeId[:6]>`** у позднего (оба резолвятся).
  `TryResolve`, `DeviceStatus.Name` (web-UI показывает ровно то, что резолвится),
  `DeviceEvent.Name` — по `DirectoryName`. Legacy: без имени → `node-<nodeId[:8]>`.
- Клиент: `MeshNode.Options.Name` — имя из конфига (`gen-config --name` / invite UI)
  регистрируется вместо OS-хостнейма (контракт web-api: «deviceName becomes the DNS label»
  теперь исполняемый). `up` передаёт `cfg?.Name`.
- `Program.cs`: `serve --dns` (UDP :53, нужен root) / `--dns-port PORT` (any port) —
  встроенный DNS-сервер на живом сервере; печать `dns : :PORT  zone 'idnet.'` при старте.
- **Тесты**: `DnsServerTests.cs` (юнит, фейковый directory: rcode'ы, кейсы, точки в имени,
  TTL, eviction, нормализатор) + `DnsIntegrationTests.cs` (реальный сервер: резолв по
  sanitized-имени, изоляция между сетями, коллизия-суффикс, offline → NXDOMAIN).
  Общий control/DNS хелпер вынесен в `tests/IdNet.Tests/ControlClient.cs`.
- Контракт синхронизирован: `Registry.cs` (комменты `DeviceStatus.Name`/`IDeviceDirectory`),
  `knowledge-base/web-api-contract.md` (секция «DNS note — implemented» + devices: только
  live-члены, name = резолвимый лейбл).



**Финал (T8+T9) — ГОТОВ:**
- **T8** — `tests/IdNet.Tests/MultiNetworkDataPlaneTests.cs` (4 теста, реальные MeshNode + loopback TUN, не только control plane):
  - две ноды в именованной сети «work» обмениваются пакетами TUN↔TUN (direct и `ForceRelay`);
  - изоляция на data plane: нода из «default» не видит чужую в peers, пакет в чужой overlay IP не
    долетает, **поддельный relay-фрейм** через серверный UDP (чужой dstId, `Wire.Encode`) дропается
    server-side (`RelayTo` требует src+dst в одной сети) — TUN цели молчит;
  - сквозная цепочка «имя из конфига → регистрация → DNS-ответ»: `office-phone.work.idnet` резолвится
    в overlay IP, вторая нода с тем же именем получает суффикс `-<nodeId[:6]>`, и имена из DNS-зоны
    = имена из management-плана (`GetDevices`).
  - Регрессии после слияния: полный свит **106/106 green**, 0 warnings (почищены CS8602/CS8604 в
    ранее закоммиченном коде `DnsServer`/`NetworkStore`/`CoordinationServer`).
- **T9** — доки:
  - `README.md`: секции «Multiple networks on one server», «Web management UI», «DNS by name»;
  - `knowledge-base/deploy-run.md`: секция «Multi-network, web UI and DNS (optional flags)» —
    флаг за флагом: `--networks`, `--web/--web-host/--web-token`, `--dns/--dns-port`, клиентские
    `up --network`, `gen-config --network --name`, настройка резолвера;
  - `knowledge-base/security-and-limitations.md`: новые подсекции (Web UI — токен как единственный
    guard, DNS-зона выдаёт имена/online, мульти-сеть — управление/роутинг, а не крипто-граница:
    data plane не партиционирован сетями, прямая сессия возможна при out-of-band утечке ключей) +
    правки устаревших мест (PSK per network, persistence `networks.json`, «remove device» ≠ revocation);
  - `knowledge-base/wire-protocol.md`: поля `Register.Network/Gateway/ClientVersion`,
    `Registered.Subnet/ServerVersion`, новый `rejected`, network-bound MAC;
  - `knowledge-base/server.md` (баннер «multi-network — всё per `Net`»), `architecture.md`
    (подсети/маршруты), `knowledge-base/README.md` (индекс + source layout).
Зафиксировать до старта остальных:
- интерфейс реестра в Core: `INetworkRegistry` (сети, участники, статусы) и
  `IDeviceDirectory` (имя → overlay IP) для DNS;
- JSON-форма REST API (`/api/networks`, `/devices`, `/invite`, `/events`) — как контракт
  в этом файле или отдельной секцией.
Всё остальное строится по контракту и тестируется на моках, поэтому треки расходятся
параллельно сразу после T0.

### Трек A — Core: мульти-сети (после T0) ✅ ГОТОВ
- **T1** ✅ Мульти-сеть в `CoordinationServer`: модель сети, реестры по сетям,
  `Register.Network`, MAC с network id, изоляция relay/punch/broadcast, подсети и leases
  per-network. Крупная задача, только этот трек трогает протокол и существующие тесты.
- **T2** Хранилище `networks.json` + CRUD-сервис (PSK генерит сервер). Параллельно с T1:
  зависит от модели из T0, не от рефакторинга; слияние — точечное.

### Трек B — Web UI (после T0, параллельно треку A) ✅ ГОТОВ
- **T3** ✅ Каркас ASP.NET в `serve`: флаг `--web [PORT]` (+`--web-host`, `--web-token`),
  bind на localhost, admin-токен (Bearer, `?token=` для SSE), раздача embedded-статики.
- **T4** ✅ REST + SSE endpoints поверх `INetworkRegistry`/`INetworkAdmin` — подключены
  нативно: с `--networks` читает живой сервер + `NetworkStore`, без — `SingleNetworkRegistry`
  (CRUD → 501, инвайты рабочие).
- **T5** ✅ Фронт: один статический HTML+JS без сборки — список сетей, таблица устройств
  live через SSE, «Add device» (инвайт → скачивание/копирование конфига), CRUD сетей.

### Трек C — DNS (после T0, параллельно A и B) ✅ ГОТОВ
- **T6** ✅ Компонент UDP DNS-сервера поверх `IDeviceDirectory`: `<имя>.<сеть>.idnet` → IP,
  санитизация имён в labels, коллизии через суффикс nodeId. Юнит-тесты на фейковом
  directory — без зависимости от T1.
- **T7** ✅ Врезка в `serve` (`--dns` / `--dns-port`) + клиентская часть: имя из конфига
  (`--name` invite'а) регистрируется как DNS-имя; `--dns IP` для full-tunnel уже был.

### Финал — интеграция (последовательно) ✅ ГОТОВ
- **T8** ✅ `MultiNetworkDataPlaneTests.cs`: две сети на одном порту на уровне data plane (реальные
  MeshNode + TUN), изоляция relay (включая поддельный `Wire.Encode`-фрейм), DNS-резолв имени из
  реестра end-to-end, коллизия имён; свит 106/106, 0 warnings.
- **T9** ✅ README (web UI, мульти-сети, DNS), `deploy-run.md`, security notes (web UI токен,
  DNS-зона, границы изоляции мульти-сетей) + синхронизация wire/server/architecture-док.

### Граф зависимостей

```
            ┌─ T1 мульти-сети Core ─────────┐
T0 контракты ├─ T2 networks.json CRUD ───────┤
            ├─ T3 каркас web → T4 endpoints ─┼─→ T8 интеграция+тесты → T9 доки
            │                    T5 фронт  ──┤
            └─ T6 DNS-компонент → T7 врезка ─┘
```

Параллельно после T0 работают три независимых трека: A (T1∥T2), B (T3→T4, T5), C (T6).
Точки синхронизации — только слияние в T8; конфликты файлов минимальны (A трогает Core,
B — новый проект/папку web, C — один новый файл + `Program.cs`).

## Порядок работ

1 → 2 → 3 → 4 по этапам фич (UI без мульти-сетей пришлось бы переделывать); внутри —
параллельные треки из декомпозиции выше.

## Открытые вопросы

1. Регистрация — только генерация конфига/приглашения, или нужен **approval-режим**
   («запрос на джойн» с кнопкой в UI)? Это меняет протокол (pending-статус при Register).
   **Не решено** — MVP остаётся invite-only.
2. DNS — вариант A ок? **Решено: A** (встроенный DNS-сервер, T6–T7).
