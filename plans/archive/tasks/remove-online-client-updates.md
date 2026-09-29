---
type: task
status: completed
created: 2026-09-24
completed: 2026-09-24 (284f97b)
---

# Удалить online-обновление клиентов

## Status: Completed (2026-09-24 — 284f97b)

## Summary

Полное удаление устаревшего функционала in-band обновления клиентов через сервер. Включает серверный хранилище артефактов (`UpdateStore`, `IUpdateAdmin`, `IUpdateSource`), протокольные сообщения (`UpdateOffer`, `UpdateRequest`, `UpdateData`, `UpdateEnd`, `UpdateError`), логику предложения обновлений при регистрации, клиентскую сторону загрузки (Desktop/Android), web UI секцию "client updates" и все связанные тесты. Функционал не актуален и подлежит удалению целиком.

## Context

Функционал был реализован для распространения обновлений клиентов через серверный control channel. На данный момент признан устаревшим. Код распределён по нескольким проектам: `IdNet.Core` (протокол + store), `IdNet.Server` (web API + static UI), `IdNet.Desktop` (Engine/DesktopApp), `IdNet.Droid` (VpnService/MainActivity), `tests/IdNet.Tests`.

Связанные файлы и символы:

**IdNet.Core:**
- `UpdateStore.cs` — весь файл (`UpdateInfo`, `IUpdateAdmin`, `IUpdateSource`, `UpdateStore`)
- `Control.cs` — `UpdateOffer`, `UpdateRequest`, `UpdateData`, `UpdateEnd`, `UpdateError`, поле `Registered.LatestUpdate`, JsonDerivedType атрибуты, поле `Register.Platform`
- `AppVersion.cs` — `AppVersion.Compare` (используется только для update offers; `AppVersion.Current` может остаться)
- `CoordinationServer.cs` — обработка `UpdateRequest`, логика `LatestNewer` при регистрации, метод стриминга артефактов
- `MeshNode.cs` — `PendingUpdate`, `UpdateAvailable` event, `DownloadUpdateAsync`, `DownloadState`, обработка `UpdateData`/`UpdateError`

**IdNet.Server:**
- `Web/WebServer.cs` — API эндпоинты `/api/updates`, передача `IUpdateSource` в `CoordinationServer`
- `Web/static/app.js` — секция "client updates" (строки ~447–530)
- `Web/static/index.html` — кнопка `#updates`
- `Program.cs` — создание `UpdateStore`, передача в `WebServer`/`CoordinationServer`, упоминание `updates.json` в выводе

**IdNet.Desktop:**
- `Engine.cs` — `_updateOffer`, `UpdateOffer` property, `OnNodeUpdateOffer`, `DownloadUpdateAsync` вызов
- `DesktopApp.cs` — логирование `UpdateOffer`

**IdNet.Droid:**
- `IdNetVpnService.cs` — `UpdateOffer` static field, `OnServerUpdateOffer`, download logic
- `MainActivity.cs` — проверка `UpdateOffer`

**Tests:**
- `tests/IdNet.Tests/UpdateTests.cs` — весь файл
- `tests/IdNet.Tests/ControlClient.cs` — `FetchUpdateAsync`

## Scope

**Включено:**
- Удаление всех перечисленных выше файлов/символов
- Удаление `updates.json` из data dir (runtime cleanup не требуется — файл просто перестанет читаться)
- Очистка ссылок на удалённые типы во всём solution

**Исключено:**
- `AppVersion.Current` и `Resolve()` — остаются, используются для диагностики
- Поле `Register.ClientVersion` — используется для диагностики, не связано с update offers напрямую
- Миграция данных `updates.json` / `updates/` директории — оператор удаляет вручную при необходимости

## Acceptance Criteria

- [ ] `UpdateStore.cs` удалён
- [ ] Все update-типы удалены из `Control.cs` (`UpdateOffer`, `UpdateRequest`, `UpdateData`, `UpdateEnd`, `UpdateError`, `Registered.LatestUpdate`, JsonDerivedType)
- [ ] `Register.Platform` удалён (если не используется elsewhere для диагностики)
- [ ] `AppVersion.Compare` удалён (или помечен obsolete если есть внешние потребители)
- [ ] `CoordinationServer` не содержит update-логику (конструктор без `IUpdateSource`, регистрация без offer, нет обработки `UpdateRequest`)
- [ ] `MeshNode` не содержит update-код (`PendingUpdate`, `UpdateAvailable`, `DownloadUpdateAsync`, `DownloadState`)
- [ ] Web API `/api/updates` удалён из `WebServer.cs`
- [ ] Web UI секция "client updates" удалена из `app.js` и `index.html`
- [ ] `Program.cs` не создаёт `UpdateStore`, не упоминает `updates.json`
- [ ] Desktop `Engine.cs` / `DesktopApp.cs` не содержат update-код
- [ ] Android `IdNetVpnService.cs` / `MainActivity.cs` не содержат update-код
- [ ] `UpdateTests.cs` удалён, `ControlClient.FetchUpdateAsync` удалён
- [ ] Solution компилируется без ошибок
- [ ] Все оставшиеся тесты проходят

## Approach

1. Удалить `UpdateStore.cs` целиком
2. Удалить update-типы из `Control.cs`, убрать `LatestUpdate` из `Registered`, убрать `Platform` из `Register` (после проверки что нигде больше не используется)
3. Удалить `AppVersion.Compare` (оставить `Current`/`Resolve`)
4. Вычистить `CoordinationServer.cs`: убрать параметр `IUpdateSource`, обработку `UpdateRequest`, формирование `UpdateOffer` при регистрации, метод стриминга
5. Вычистить `MeshNode.cs`: убрать `PendingUpdate`, `UpdateAvailable`, `DownloadUpdateAsync`, `DownloadState`, обработку update-фреймов
6. Удалить web API и UI секцию
7. Вычистить `Program.cs`
8. Вычистить Desktop и Android клиенты
9. Удалить тесты
10. Собрать solution, прогнать тесты

## Risks & Open Questions

- Проверить, используется ли `Register.Platform` где-то помимо update offers (диагностика, статистика). Если да — оставить поле но убрать update-семантику.
- Проверить, используется ли `AppVersion.Compare` вне update-кода.
- Убедиться что старые клиенты, которые ещё шлют `upd-req` фреймы, получат корректный ответ (или хотя бы не crash). Возможно стоит оставить no-op обработку с logging на переходный период.
