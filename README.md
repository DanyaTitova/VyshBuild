# ВышBuild
Микросервисный для приёма домашних работ, проверки «на сборку» и формирования отчётов по заданиям.
## Требования к окружению

- **Docker** 24.0+ и **Docker Compose** v2+ (Docker Desktop или Docker Engine).
- Свободный порт **`8080`** на хосте.
- Интернет при первой сборке (для скачивания образов `.NET 8.0 SDK` / `ASP.NET Runtime`).

## Сборка и запуск

```bash
docker compose up --build
```
Swagger UI для тестирования всех методов: http://localhost:8080/swaggern\
Остановка контейнеров: docker compose down

## Архитектура
Система состоит из трёх контейнеров в сети vyshbuild-net и двух изолированных баз SQLite:n\
- **Gateway.Api** — единая точка входа. Принимает запросы, оркестрирует сдачу, проксирует отчёты и возвращает понятные ошибки при падении внутренних сервисов. Своей БД не имеет.
- **Store.Service** — сохраняет загруженные файлы на диск (/app/storage) и их метаданные в store.db (POST /api/files, GET /api/files/{id}).
- **Analysis.Service** — учитывает сдачи и хранит отчёты в analysis.db, проверяет проект на собираемость, отдаёт сводку по заданию и текстовую карточку билда.

## Сценарий сдачи (end-to-end)
1. Клиент отправляет POST /api/submissions (studentName, assignmentId, file) в Gateway.Api.

2. Gateway.Api синхронно передаёт файл в Store.Service (POST /api/files), тот сохраняет его и возвращает artifactId.

3. Gateway.Api синхронно вызывает Analysis.Service с метаданными и artifactId.

4. Analysis.Service скачивает файл из Store.Service, прогоняет проверки, сохраняет сдачу и отчёт в analysis.db и возвращает результат.

5. Gateway.Api отдаёт клиенту итоговый JSON со статусом (GREEN / RED), списком проверок и ссылкой на карточку отчёта.

## Обработка отказов сервисов
Упал **Store.Service**: Gateway.Api перехватывает сетевую ошибку/таймаут и возвращает 503 Service Unavailable с JSON-описанием (FailedService: "Store.Service"), не вызывая анализ.

Упал **Analysis.Service** при сдаче: файл уже сохранён в Store.Service — шлюз возвращает 503 Service Unavailable с указанием сохранённого artifactId.

Упал **Analysis.Service** при запросе отчётов/карточки: шлюз возвращает 503 Service Unavailable вместо обрыва соединения.

## Роль ИИ
ИИ использовался для уточнения синтаксиса конфигурации docker-compose.yml и подсказок по оформлению Swagger в Minimal API.
