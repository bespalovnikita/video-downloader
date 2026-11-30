# Контракт Windows ↔ VPS

Версия 1 использует Basic-аутентификацию и заголовок `X-Video-Downloader: 1` для изменений. В [v1.json](v1.json) закреплены обязательные поля прежнего запроса, минимальный ответ о возможностях и пределы хранения.

| Запрос | Наблюдаемое поведение |
| --- | --- |
| `GET /api/remote/capabilities` | `version` и `maxConcurrent` обязательны. `freeDiskBytes` опционален. |
| `PUT /api/remote/jobs/{id}` | Повтор того же запроса использует существующее задание. Другой URL или параметры с тем же ID дают `409`. |
| `GET /api/remote/jobs/{id}/file` | Сильный ETag связывает частичный файл с копией на VPS. Запрос недостающих байтов с совпадающим `If-Range` получает `206` и `Content-Range`. |
| `POST /api/remote/jobs/{id}/received` | Подтверждение после локальной публикации меняет `completed` на `received` и освобождает квоту. Повторный запрос тоже получает `204`. |
| `GET /api/remote/jobs/{id}` после истечения срока | Совместимый ответ `failed` с `expired: true`. Запрос файла получает `410`. |

Сценарий [vps-contract.py](../../vps-contract.py) запускает реальную очередь с SQLite, yt-dlp и ffprobe. Локальный HTTP-источник отдаёт специально сгенерированный ролик. Тест обрывает ответ после принятия задания, посередине передачи и после обработки подтверждения. Скомпилированный клиент Windows повторяет отправку, запрашивает остаток и доставляет сохранённое подтверждение после запуска нового процесса. Второй готовый файл позволяет проверить точное освобождение квоты. Смещение срока меняется только в изолированной SQLite-базе теста. Совместимость с прежней формой ответа проверяется на фикстуре версии 1.

Для запуска на Linux нужны .NET 8 SDK, Python 3.12, FFmpeg и зависимости из [requirements.runtime.txt](../../../server/requirements.runtime.txt).

```sh
dotnet build src/VideoDownloader/VideoDownloader.csproj -c Release -p:EnableWindowsTargeting=true
dotnet build tests/VideoDownloader.VpsContractTests/VideoDownloader.VpsContractTests.csproj -c Release
python tests/vps-contract.py dotnet tests/VideoDownloader.VpsContractTests/bin/Release/net8.0/VideoDownloader.VpsContractTests.dll
```
