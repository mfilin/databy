# Spike: ClickHouse 25.9 / 26.x — драйвер, сессии, readonly, отмена, типы и JOIN

Цель: проверить на реальных серверах ClickHouse допущения, от которых зависят TASK-031…034:
драйвер и версия, профиль `readonly`, передача списков ключей, сессии и временные таблицы,
отмена запросов, параметризованные представления, типы результата, `ASOF`/`LEFT JOIN`,
HTTP-лимиты, тексты ошибок и поведение на Windows/Linux.

Спайк изолирован в `spike/clickhouse/`:

- не входит в `Databy.Reports.sln`;
- не запускается в CI;
- не меняет `src/`, тесты и основные настройки;
- сгенерированные данные и результаты (`spike/clickhouse/out/`) не коммитятся.

Дата замеров: **2026-12-02**.

## Содержание

- [Как воспроизвести](#как-воспроизвести)
- [Версии, драйвер и данные](#версии-драйвер-и-данные)
- [Параметры машины](#параметры-машины)
- [Результаты по сценариям](#результаты-по-сценариям)
- [Отличия 25.9 и 26.8](#отличия-259-и-268)
- [Решения D1–D9](#решения-d1d9)
- [Что это значит для TASK-031…034](#что-это-значит-для-task-031034)
- [Ограничения](#ограничения)
- [Ссылки](#ссылки)

## Как воспроизвести

Требуется Docker Desktop и .NET 8 SDK. Все команды — из корня репозитория.

```powershell
docker compose -f spike/clickhouse/docker-compose.yml up -d

# Схема, пользователи, demo.orgs на 10 млн строк.
dotnet run --project spike/clickhouse/src/Databy.Spike.ClickHouse -- init --server all

# Все 13 сценариев на обеих версиях.
dotnet run --project spike/clickhouse/src/Databy.Spike.ClickHouse -- run all --server 259
dotnet run --project spike/clickhouse/src/Databy.Spike.ClickHouse -- run all --server 268

# Сводка по сохранённым результатам.
dotnet run --project spike/clickhouse/src/Databy.Spike.ClickHouse -- status
```

Порты: `259` — `http://127.0.0.1:18123`, `268` — `http://127.0.0.1:28123`.
Версии образов задаются переменными `CLICKHOUSE_259_TAG` / `CLICKHOUSE_268_TAG`.

`init` создаёт схему, пользователей и `demo.orgs`; повторный запуск пересоздаёт объекты.
Только схема без 10 млн строк: `init --server all --no-orgs`. Только `demo.orgs`: `seed`.

### Реальный сервер (опционально)

Сценарий `real` запускается только при наличии строки подключения в `SPIKE_CH_REAL`;
значение не коммитится и не печатается:

```powershell
$env:SPIKE_CH_REAL = "Host=...;Port=8123;Username=databy_test;Password=...;Database=..."
dotnet run --project spike/clickhouse/src/Databy.Spike.ClickHouse -- real
```

На реальном сервере выполняется подмножество `3.2`, `3.3`, `3.4`, `3.6`, `3.12`;
тяжёлые замеры на 1 млн строк не запускаются.

### Состав спайка

| Путь | Назначение |
| --- | --- |
| `docker-compose.yml` | два сервера ClickHouse, разные хост-порты и тома |
| `clickhouse/users.d/spike-users.xml` | только `spike_admin` (инициализация, `access_management`) |
| `clickhouse/users.d/default-user.xml` | `default` доступен только изнутри контейнера |
| `clickhouse/config.d/spike-server.xml` | `listen_host`, таймаут сессии, `Europe/Moscow` |
| `sql/01_schema.sql` | `reports.demo_sales`, `demo.types`, view, пользователи `spike_ro2`/`spike_ro1` |
| `sql/02_orgs.sql` | `demo.orgs` — 10 млн строк, генерируются на сервере |
| `sql/99_reset.sql` | необязательный сброс объектов |
| `src/Databy.Spike.ClickHouse/` | консольное приложение со сценариями |

## Версии, драйвер и данные

| Компонент | Версия |
| --- | --- |
| ClickHouse A | `25.9.2.1` (официальная сборка) |
| ClickHouse B | `26.8.26.12` (официальная сборка) |
| Драйвер | `ClickHouse.Driver` **1.5.0** (выпущен 2026-09-28, на момент спайка старше двух недель) |
| .NET | 8.0.33 |

Версия драйвера закреплена в `Databy.Spike.ClickHouse.csproj`; обе версии сервера
проверены одним и тем же кодом и одним и тем же набором сценариев.

### Данные

| Объект | Объём | Как создаётся |
| --- | --- | --- |
| `reports.demo_sales` | 8 строк | `sql/01_schema.sql`, соответствует `examples/clickhouse/schema.sql` |
| `demo.types` | 1 строка × 27 типов | `sql/01_schema.sql`, матрица типов |
| `demo.orgs` | 10 000 000 строк | `sql/02_orgs.sql`: 1 млн ИНН × 10 версий записи |
| списки ключей | 100 000 и 1 000 000 строк | генерируются в процессе (`KeyRows`, `KeyRowsWithDate`), по сети только бинарная вставка |

Списки содержат `row_id`, ИНН (10 цифр) и дату; для `ASOF JOIN` дата распределена
по 10 годам. В репозиторий данные не попадают. `demo.types` создаётся как `MergeTree`,
потому что `ENGINE = Memory` теряет строки при перезапуске контейнера (проверено:
после рестарта Docker таблица была пустой, `count() = 0`).

## Параметры машины

- Windows 11 Pro 10.0.26100 (x64), AMD Ryzen 7 5700X (8 ядер / 16 потоков), 32 ГБ RAM.
- .NET SDK 8.0.33, Docker 29.10.1 (Docker Desktop, Linux-контейнеры).
- Linux-прогон 3.13: контейнер `mcr.microsoft.com/dotnet/sdk:8.0` (Debian 12 bookworm,
  .NET 8.0.34), приложение из той же сборки, ClickHouse — на хосте.
- Остальные замеры — на локальном Docker, не на железе заказчика.

## Результаты по сценариям

Все 13 сценариев пройдены на обеих версиях. Ниже — измерения и наблюдения;
полные ответы сохранены в `spike/clickhouse/out/results-259.json` и `results-268.json`
(каталог в `.gitignore`).

### 3.1. Параметры и лимит URI

Списки ИНН проверялись тремя способами: raw HTTP GET, параметры драйвера в URL,
`UseFormDataParameters=true`.

| Способ | Объём | Результат |
| --- | --- | --- |
| raw GET | 64 КиБ | `200 OK` |
| raw GET | 512 КиБ | `500`, `Field value too long` (код 1000) |
| raw GET | 1 023,5 КиБ (под 1 МиБ) | `500`, `Field value too long` |
| raw GET | 1,05 МиБ | `400 Bad Request` (превышен `http_max_uri_size`) |
| GET, 100k ИНН | 1,24 МБ raw / 1,81 МБ urlencoded | `400 Bad Request` |
| драйвер, URI, 1 000 ИНН | 12,7 КБ | `ok`, 1 000 строк, 38 мс |
| драйвер, URI, 100 000 ИНН | 1,24 МБ | `System.UriFormatException: Invalid URI: The Uri string is too long.` |
| драйвер, form-data, 100 000 ИНН | 1,24 МБ | `ClickHouseServerException`, код 1000, `Field value too long` |
| драйвер, form-data, 1 000 000 ИНН | 12,4 МБ | то же |
| form-data после поднятия `http_max_field_value_size` до 20 МиБ на запрос | 12,4 МБ | то же, `Field value too long` |

Серверные лимиты по умолчанию: `http_max_uri_size = 1 048 576`,
`http_max_field_value_size = 131 072` (128 КиБ), `http_max_fields = 1 000 000`.
Ошибка `Field value too long` приходит от HTML-парсера Poco, а не от проверки
настройки: поднятие `http_max_field_value_size` до 20 МиБ на запрос не помогло.

**Вывод:** списки ключей нельзя передавать ни в URL, ни в form-data.
Единственный проверенный путь — временная таблица в сессии (3.2, 3.8).

### 3.2. Сессия и временная таблица под `readonly = 2`

| Проверка | 25.9 | 26.8 |
| --- | --- | --- |
| `CREATE TEMPORARY TABLE` | ok | ok |
| вставка 100 строк | 33 мс | 93 мс |
| вставка 100 000 строк | 53 мс (1,88 млн строк/с) | 115 мс (0,86 млн строк/с) |
| `count()` после вставки | 100 / 100 000 | 100 / 100 000 |
| другая сессия видит таблицу | нет, код 60 `UNKNOWN_TABLE` | нет, код 60 |
| таблица без `session_id` | создаётся, но не видна в следующем запросе | то же |
| `CREATE VIEW` над временной таблицей | ошибка | ошибка |
| `DROP TEMPORARY TABLE` | ok, после `DROP` таблица не видна | ok |

Настройки пользователя в сессии: `readonly=2`, `max_execution_time=60`,
`max_memory_usage=4 000 000 000`, `max_result_rows=1 000 000`,
`max_result_bytes=1 000 000 000`.

**Вывод:** для списков обязательны `UseSession = true` и уникальный `session_id`
на одну операцию отчёта. Временная таблица живёт в сессии; без `session_id` она
существует только внутри одного HTTP-запроса. `CREATE TEMPORARY TABLE` разрешён
`readonly = 2` при наличии отдельного гранта `CREATE TEMPORARY TABLE`; у `spike_ro1`
такой грант тоже есть, но `readonly = 1` всё равно возвращает 164.

### 3.3. Профили `readonly = 1` / `readonly = 2` и лимиты

| Проверка | `spike_ro2` (`readonly=2`) | `spike_ro1` (`readonly=1`) |
| --- | --- | --- |
| `SELECT` из `reports`/`demo` | ok | ok |
| смена настройки на запрос (`max_execution_time=5`) | ok, `getSetting = 5` | ошибка 164 `READONLY` |
| смена `readonly` | ошибка 164 | ошибка 164 |
| `CREATE TABLE` (постоянная) | ошибка 497 | ошибка 497 |
| `INSERT` в существующую таблицу | ошибка 497 | ошибка 497 |
| `CREATE TEMPORARY TABLE` | ok | ошибка 164 `READONLY` |
| чтение `system.users` | ошибка | ошибка |
| клиент драйвера по умолчанию | ok | **ошибка 164** |

Причина ошибки `spike_ro1` с клиентом по умолчанию различается:

- 25.9: `Cannot modify 'enable_http_compression' setting in readonly mode`;
- 26.8: `Cannot modify 'input_format_binary_read_json_as_string' setting in readonly mode`.

С клиентом `UseCompression=false, JsonReadMode=None, JsonWriteMode=None` пользователь
`readonly = 1` работает: `SELECT 42` и `SELECT count() FROM reports.demo_sales` (8 строк).
Даже при `UseCompression=false` нельзя явно отправлять `enable_http_compression`:
на 26.8 такой запрос всё равно отклоняется.

**Вывод:** продуктовый пользователь ClickHouse — `readonly = 2` с `SELECT` на нужные
базы и `CREATE TEMPORARY TABLE`. `readonly = 1` годится только для простых отчётов
без списков и только со специально настроенным клиентом (без JSON/compression-настроек).

### 3.4. Отмена запроса, `KILL QUERY` и права `readonly = 2`

| Проверка | 25.9 | 26.8 |
| --- | --- | --- |
| `CancellationToken` через 2 с | `TaskCanceledException` через 2 010 мс | то же |
| запрос в `system.processes` через 10 с после отмены | **1** (не остановился) | **1** |
| `KILL QUERY ... SYNC` тем же `spike_ro2` | `finished` | `finished` |
| после `KILL` | `system.processes = 0` | `0` |
| `KILL QUERY` от `spike_admin` | `finished` | `finished` |
| ожидание задачи после `KILL` | код 394 `QUERY_WAS_CANCELLED` | то же |
| отмена во время чтения потока | исключение драйвера (текст бинарный), `system.processes = 0` | то же |

**Вывод:** `CancellationToken` останавливает только ожидание на клиенте; серверный
запрос продолжает работать. Для гарантированной остановки нужно отправлять
`KILL QUERY WHERE query_id = '...' SYNC`. `readonly = 2` может убить собственный
запрос; `spike_admin` — любой. Поэтому каждому запросу нужно задавать `QueryId`
и сохранять его до завершения.

### 3.5. Параметризованное представление

`reports.v_sales_by_cities` с `{p_from:Date}` и `{p_to:Date}`:

- обычный вызов с параметрами — 8 строк;
- вызов с литеральными аргументами `v_sales_by_cities(p_from = '2026-10-01', p_to = '2026-10-31')` — 8 строк;
- отсутствующий параметр — код 456 ``Substitution `p_to` is not set``;
- параметры `Date`, `Decimal(18,2)`, `String` (включая `O'Reilly`) передаются корректно.

**Вывод:** параметризованные view пригодны; параметры должны передаваться через
`ClickHouseParameterCollection`, а не склейкой SQL.

### 3.6. Типы результата

`demo.types` содержит 27 колонок. Фактическое представление в драйвере 1.5.0:

| ClickHouse | CLR | Наблюдение |
| --- | --- | --- |
| `UInt8` | `Byte` | — |
| `Int8` / `Int64` | `SByte` / `Int64` | — |
| `UInt64` | `UInt64` | `18 446 744 073 709 551 615` без потерь |
| `Int128` / `UInt256` | `System.Numerics.BigInteger` | значения без потерь |
| `Float32` / `Float64` | `Single` / `Double` | — |
| `Decimal64(2)` / `Decimal128(10)` | `ClickHouse.Driver.Numerics.ClickHouseDecimal` | `1234567890.12`, `12345678901234567890.1234567890` |
| `Date` / `Date32` | `DateTime` | `Kind = Utc` |
| `DateTime('Europe/Moscow')` | `DateTime` | `Kind = Unspecified`, wall clock 12:34:56 |
| `DateTime64(3, 'Europe/Moscow')` | `DateTime` | `Kind = Unspecified`, 12:34:56.789 |
| `DateTime('UTC')` | `DateTime` | `Kind = Utc` |
| `DateTime` (без зоны) | `DateTime` | **UTC-wall-clock**, см. ниже |
| `Nullable(String)` / `Nullable(Int32)` | `String` / `Int32` | `IsDBNull = true`, значение `NULL` |
| `LowCardinality(String)` / `Enum8` | `String` | — |
| `FixedString(4)` | `String` | возвращает `ab\0\0` — хвостовые NUL сохраняются |
| `UUID` | `Guid` | — |
| `IPv4` / `IPv6` | `System.Net.IPAddress` | — |
| `Bool` | `Boolean` | — |
| `Array(Int32)` | `Int32[]` | — |
| `Map(String, Int32)` | `Dictionary<string, int>` | — |
| `Tuple(Int32, String)` | `System.Tuple<int, string>` | — |

`GetDataTypeName` возвращает исходный тип ClickHouse (например,
`DateTime64(3, 'Europe/Moscow')`), `GetFieldType` — CLR-тип.

Ключевые находки:

1. **`DateTime` без явной зоны.** Сервер отдаёт `toDateTime('2026-10-07 12:34:56')`
   как `12:34:56` (Europe/Moscow), а драйвер — как `09:34:56` с `Kind = Unspecified`.
   Это UTC-wall-clock: драйвер при отсутствии зоны в типе колонки переводит instant
   в UTC (`AbstractDateTimeType.ToDateTime`, строки 147–158). Для продуктовых схем
   нужно всегда указывать зону у `DateTime`/`DateTime64`.
2. **`GetDateTimeOffset`** для `DateTime('Europe/Moscow')` даёт
   `2026-10-07T12:34:56+03:00`; `GetDateTime` — `Unspecified`.
3. **Параметры `DateTime`.** `new DateTime(2026-10-07 12:34:56, Kind = Utc)`
   в `{p_dt:DateTime('Europe/Moscow')}` превращается в `15:34:56`
   (UTC → MSK). `Kind = Unspecified` остаётся `12:34:56` (3.13). Это важно:
   для «настенного» времени из UI нужно `Unspecified`, для реального instant — `Utc`.
4. **`Decimal(38,10)`** нельзя без потерь привести к `decimal`;
   `ClickHouseDecimal.ToString()` убирает хвостовые нули
   (`…1234567890` → `…123456789`). Форматировать нужно инвариантно и не полагаться
   на масштаб в строке.
5. **`FixedString`** приходит с NUL-добивкой; при записи в stage/xlsx её нужно срезать.
6. **Массивы и Map/Tuple** приходят CLR-коллекциями; `StageValueFormatter`,
   построенный на `IFormattable`, отдаст для них `System.Int32[]` / тип словаря,
   поэтому нужен явный форматтер для ClickHouse-провайдера.

### 3.7. 1 млн строк × 12 колонок и вставка 1 млн ключей

| Метрика | 25.9 | 26.8 |
| --- | --- | --- |
| чтение 1 млн × 12 | 3 524 мс (283 739 строк/с) | 3 142 мс (318 170 строк/с) |
| `GC.GetTotalAllocatedBytes` | 1,97 ГБ | 1,96 ГБ |
| `WorkingSet` peak | 70,25 МБ | 354,64 МБ |
| `sum(id)` | 499 999 500 000 | 499 999 500 000 |
| вставка 1 млн ключей | 430 мс (2,33 млн строк/с) | 930 мс (1,08 млн строк/с) |
| аллокации при вставке | 139,46 МБ | 137,51 МБ |

Замер чтения включает форматирование каждой строки в сценарии, поэтому это верхняя
оценка, а не чистый сетевой throughput. Батч вставки драйвера по умолчанию —
100 000 строк (`InsertOptions.BatchSize`), вставка последовательная.

**Вывод:** 1 млн строк и 1 млн ключей обрабатываются штатно на обеих версиях;
отдельного streaming-механизма для чтения не требуется, но форматирование
не должно создавать лишних копий.

### 3.8. `ASOF` / `INNER JOIN` на `demo.orgs`

Запрос:

```sql
SELECT k.row_id, o.inn, o.name, o.status, o.valid_from
FROM input_keys AS k
ASOF LEFT JOIN demo.orgs AS o
    ON k.p_inn = o.inn AND k.p_date >= o.valid_from
ORDER BY k.row_id
```

| Метрика | 25.9 | 26.8 |
| --- | --- | --- |
| вставка 100 000 ключей | 84 мс | 91 мс |
| `ASOF LEFT JOIN` 100 000 | 1 654 мс | 507 мс |
| совпало строк | 100 000 | 100 000 |
| порядок `row_id` | упорядочен | упорядочен |
| аллокации чтения | 83,62 МБ | 83,6 МБ |
| `ASOF INNER JOIN` | 100 000 | 100 000 |
| обычный `LEFT JOIN` по ИНН, 10 ключей | 100 строк (×10 версий) | 100 |
| вставка 1 млн ключей | 455 мс | 858 мс |
| `ASOF` 1 млн | 1 135 мс | 220 мс |

Проверка имён первых 20 организаций совпала с ожидаемой. Без `ORDER BY` строки
на практике тоже шли по возрастанию `row_id`, но это не гарантия: порядок нужно
задавать явно.

**Вывод:** для списков по версиям организации нужен `ASOF LEFT JOIN` с условием
`k.p_inn = o.inn AND k.p_date >= o.valid_from` и обязательным
`ORDER BY k.row_id`. Обычный `LEFT JOIN` размножает строки по числу версий.

### 3.9. `LEFT JOIN`, `join_use_nulls` и `NULL`

Вход: 1 000 ключей, из них 500 совпадают с ИНН организации (у каждой 10 версий),
500 — нет.

| Запрос | `join_use_nulls` | Всего строк | `isNull(o.inn)` | `o.inn = ''` | `o.name = ''` |
| --- | --- | --- | --- | --- | --- |
| `LEFT JOIN` | 0 | 5 500 | 0 | 500 | 500 |
| `LEFT JOIN` | 1 | 5 500 | 500 | 0 | 0 |
| `ASOF LEFT JOIN` | 0 | 1 000 | 0 | 500 | 500 |
| `ASOF LEFT JOIN` | 1 | 1 000 | 500 | 0 | 0 |

При `join_use_nulls = 0` отсутствующая организация даёт значения по умолчанию:
`o.inn = ''`, `o.name = ''`, `o.valid_from = 1970-01-01`. При `join_use_nulls = 1`
эти поля приходят как `NULL` (`IsDBNull = true`). Для `LEFT JOIN` без `ASOF`
10 ключей дали 100 строк — по 10 версий на совпадение; в выборке `row_id IN (0, 999)`
строка `row_id = 999` вообще вытеснялась десятью копиями `row_id = 0`.

**Вывод:** для отчётов по спискам нужно принудительно включать
`join_use_nulls = 1` (через `QueryOptions.CustomSettings`), чтобы отличать
«нет организации» от пустой строки; читатель обязан проверять `IsDBNull`.
`ORDER BY` обязателен и после `ASOF`, и после обычного `LEFT JOIN`.

### 3.10. HTTP-лимиты, таймаут и клиентские настройки

Пользователь `spike_ro2`: `max_execution_time=60`, `max_memory_usage=4 ГБ`,
`max_result_rows=1 000 000`, `max_result_bytes=1 ГБ`.

| Проверка | 25.9 | 26.8 |
| --- | --- | --- |
| `MaxExecutionTime = 2 с` | код 159, 2 013 мс | код 159, 2 006 мс |
| `max_memory_usage = 100 МБ` | код 241, 33 мс | код 241, 43 мс |
| `max_result_rows = 100` | код 396, «current rows: 10.00 thousand» | то же |
| `max_result_bytes = 1 000` | код 396, «current bytes: 78.13 KiB» | то же |
| `AcceptEncoding = "identity"` | `42` | `42` |
| `AcceptEncoding = "snappy"` | HTTP 501, `ClickHouseServerException` (код 501) | `NotSupportedException` драйвера |
| смена `max_threads=2` под `readonly=2` | ok, `getSetting = 2` | ok |

На `SELECT repeat('x', 100) FROM numbers(1000)` лимит байт не срабатывает
(по-видимому, константная строка учитывается один раз), поэтому для проверки
использован `SELECT number FROM numbers(...)`.

**Вывод:** лимиты работают и дают стабильные коды 159/241/396; их можно
переопределять на запрос под `readonly = 2`. Клиент не должен предлагать
неподдерживаемые кодеки (`snappy`); при `UseCompression=false` используйте
`identity`.

### 3.11. Тексты ошибок сервера и утечки значений

| Случай | Код | Первая строка |
| --- | --- | --- |
| синтаксис (`SELECT FROM`) | 47 | ``Unknown expression identifier `FROM` in scope SELECT FROM`` |
| нет таблицы | 60 | `Unknown table expression identifier 'demo.no_such_table' in scope SELECT count() FROM demo.no_such_table` |
| нет колонки | 47 | ``Unknown expression identifier `no_such_column` in scope SELECT no_such_column FROM demo.types`` |
| деление `intDiv(1, 0)` | 153 | `Division by zero` (`1 / 0` даёт `inf`, не ошибку) |
| плохой cast | 6 | `Cannot parse string 'abc' as UInt8` |
| нет параметра | 456 | ``Substitution `p` is not set`` |
| плохой тип параметра | 457 | `Value secret-token-123 cannot be parsed as UInt64 …` |
| `INSERT` под readonly | 497 | `Not enough privileges … grant INSERT(id) ON demo.types` |
| `CREATE TABLE` под readonly | 497 | `Not enough privileges … grant CREATE TABLE` |
| таймаут | 159 | `Timeout exceeded: elapsed 1000.270015 ms, maximum: 1000 ms` |
| память | 241 | `Query memory limit exceeded: would use 96.51 MiB … maximum: 95.37 MiB` |
| превышение строк | 396 | `Limit for result exceeded, max rows: 100.00, current rows: 10.00 thousand` |
| `url(...)` / `file(...)` / `s3(...)` | 497 | `Not enough privileges … grant READ ON URL/FILE/S3` |
| неверный пароль | 516 | `Authentication failed: password is incorrect…` |

Полный текст ошибки — 2 строки, без stack trace; при этом он содержит эхо SQL
(`query_echo_len = 11` для `SELECT FROM`). Для `BAD_QUERY_PARAMETER` (457)
в текст попадает **само значение параметра**: `contains_secret = True`.

**Вывод:** в журнал запусков сохранять код и первую строку; значения параметров
не логировать и не показывать пользователю в исходном виде. Полный текст ошибки
можно показывать только администратору.

### 3.12. Пример `sales_by_cities.sql`

`examples/clickhouse/sales_by_cities.sql` с `{p_from:Date}` / `{p_to:Date}`:

| Проверка | 25.9 | 26.8 |
| --- | --- | --- |
| строк | 8 | 8 |
| первая строка | `Москва \| 2026-10-01 \| Ноутбук Pro \| 2 \| 179980.00` | то же |
| время | 3 мс | 9 мс |
| результат совпадает с view | да | да |

**Вывод:** пример пригоден как эталон для TASK-032: параметры дат, агрегат
`quantity * unit_price`, сортировка и вывод — без особенностей.

### 3.13. Windows/Linux, культуры, BOM/CRLF

- ОС: Windows 10.0.26100, x64; .NET 8.0.33; разделитель пути `\`, newline `\r\n`.
- Культура процесса: `ru-RU`; десятичный разделитель `,`, дата `dd.MM.yyyy`.
- Чтение и параметры не зависят от культуры:
  `toDecimal64('12345.67', 2)` отформатирован как `12345.67`,
  параметр `12345.67m` прошёл как `12345.67`.
- «Сырой» `decimal.ToString()` под `ru-RU` даёт `12345,67` — это подтверждает,
  что форматирование обязано быть инвариантным.
- SQL-файл в UTF-8 с BOM и CRLF: разобран как 1 оператор, выполнен, вернул `ok-1`.
- `Date` и `DateTime` при `ru-RU` не смещаются.

Linux проверен отдельным прогоном того же сценария 3.13 в контейнере
`mcr.microsoft.com/dotnet/sdk:8.0` (Debian 12 bookworm, .NET 8.0.34), приложение —
из той же сборки, ClickHouse — на хосте:

| Проверка | Windows | Linux (контейнер) |
| --- | --- | --- |
| ОС | Windows 10.0.26100, x64 | Debian GNU/Linux 12, x64 |
| .NET | 8.0.33 | 8.0.34 |
| newline | `\r\n` | `\n` |
| разделитель пути | `\` | `/` |
| `ru-RU`: разделитель / дата | `,` / `dd.MM.yyyy` | `,` / `dd.MM.yyyy` |
| Decimal/Date/DateTime | инвариантно | инвариантно |
| параметры под `ru-RU` | проходят | проходят |
| SQL-файл UTF-8 BOM + CRLF | 1 оператор, `ok-1` | 1 оператор, `ok-1` |

Оба сервера (25.9 и 26.8) прошли 3.13 на Linux. Платформенных различий,
влияющих на форматирование или параметры, не обнаружено.

**Вывод:** форматирование и разбор SQL инвариантны к культуре и к ОС;
BOM/CRLF поддерживаются на Windows и Linux.

## Отличия 25.9 и 26.8

| Что | 25.9.2.1 | 26.8.26.12 |
| --- | --- | --- |
| API драйвера и поведение сценариев | одинаково | одинаково |
| вставка 100k ключей | 53 мс | 115 мс |
| чтение 1 млн × 12 | 3 524 мс | 3 142 мс |
| `ASOF` 100k | 1 654 мс | 507 мс |
| `ASOF` 1 млн | 1 135 мс | 220 мс |
| блокирующая настройка для `readonly=1` | `enable_http_compression` | `input_format_binary_read_json_as_string` |
| `AcceptEncoding=snappy` | HTTP 501 + `ClickHouseServerException` | `NotSupportedException` драйвера |
| текст таймаута | `2000.256174 ms` | `2000.092 ms` |
| текст лимита памяти | `96.50 MiB` | `97.61 MiB` |

Принципиальных различий, влияющих на архитектуру, нет. Различия — в
производительности и в том, какая именно настройка клиента конфликтует с
`readonly = 1`.

## Решения D1–D9

### D1. Драйвер и поддерживаемые версии

**Решение:** использовать `ClickHouse.Driver` **1.5.0**; поддерживать 25.9 и 26.x
одним кодом. Версия драйвера закреплена.

**Основание:** все 13 сценариев прошли на `25.9.2.1` и `26.8.26.12` без
версионных ветвлений; различия только в производительности и текстах ошибок.
Драйвер 1.5.0 выпущен 2026-09-28, то есть старше двух недель на дату спайка.

**Следствие:** TASK-031 может проектировать провайдер без проверки версии сервера;
диагностику версии достаточно писать в лог.

### D2. Профиль пользователя ClickHouse

**Решение:** продуктовый пользователь — `readonly = 2` с `SELECT` на нужные базы
и `CREATE TEMPORARY TABLE`. `readonly = 1` не использовать для отчётов со списками.

**Основание:** 3.3: `readonly=2` разрешает временные таблицы и смену настроек на
запрос; `readonly=1` запрещает и то, и другое; дефолтный клиент под `readonly=1`
падает на `enable_http_compression` (25.9) или `input_format_binary_read_json_as_string`
(26.8), а с `UseCompression=false` и `Json*Mode=None` работает.

**Следствие:** TASK-031 создаёт пользователя с `readonly=2` и минимальными грантами;
суперпользователь — только для инициализации контейнеров/схемы.

### D3. Передача списков ключей

**Решение:** только через временную таблицу в сессии (`input_keys`), не через
URI и не через form-data.

**Основание:** 3.1: 100k ИНН — `UriFormatException` в .NET; form-data — `Field
value too long` при 100k и 1M; поднятие `http_max_field_value_size` до 20 МиБ
не помогает; raw GET упирается в 128 КиБ на поле и 1 МиБ на URI.

**Следствие:** TASK-032/033 не проектируют «длинный IN» и не пытаются обойти
лимит настройкой; список всегда загружается бинарной вставкой в temp-таблицу.

### D4. Сессии и временные таблицы

**Решение:** `UseSession = true`, уникальный `session_id` на операцию отчёта;
временная таблица живёт до конца сессии, `DROP` — сразу после запроса.

**Основание:** 3.2: без `session_id` таблица создаётся, но не видна следующему
запросу; другая сессия её не видит (код 60); `CREATE VIEW` над temp-таблицей
невозможен; `DROP` работает. Вставка 100k — 53/115 мс.

**Следствие:** TASK-032: сессия должна быть общей для `CREATE TEMP`, `INSERT` и
основного `SELECT`; при параллельных отчётах — отдельные `session_id`.
`default_session_timeout` в спайке — 600 с.

### D5. Отмена запросов и таймауты

**Решение:** каждому запросу задавать `QueryId`; по отмене/таймауту отправлять
`KILL QUERY WHERE query_id = '...' SYNC` тем же пользователем; не полагаться
только на `CancellationToken`.

**Основание:** 3.4: после `CancellationToken` через 2 с запрос оставался в
`system.processes` все 10 с; `KILL QUERY` под `readonly=2` его остановил;
`spike_admin` тоже может; задача получила код 394.

**Следствие:** TASK-034 добавляет в провайдер `QueryId` и follow-up `KILL`;
таймаут на клиенте должен быть больше серверного `max_execution_time`, чтобы
получить код 159, а не только `TaskCanceledException`.

### D6. Параметризованные представления

**Решение:** использовать view с `{name:Type}` и `ClickHouseParameterCollection`;
не склеивать значения в SQL.

**Основание:** 3.5 и 3.12: view и пример возвращают одинаковые 8 строк;
отсутствующий параметр даёт код 456; `Date`, `Decimal`, `String` с апострофом
передаются корректно.

**Следствие:** TASK-032 может опираться на существующий `SqlValidator` и
параметры драйвера; для view достаточно проверять наличие всех плейсхолдеров.

### D7. Типы результата и форматирование

**Решение:** типы маппить по `GetDataTypeName`/`GetFieldType`, а не только по
CLR-типу; `Date`/`Date32` форматировать как дату; `DateTime` — только с явной
зоной в схеме; `Decimal` — через `ClickHouseDecimal`/инвариантную строку;
`Int128`/`UInt256` — `BigInteger`; `FixedString` — срезать NUL; массивы/Map/Tuple
форматировать явно.

**Основание:** 3.6: `Date` → `DateTime` с `Kind=Utc`; `DateTime('Europe/Moscow')`
→ `Unspecified`; `DateTime` без зоны → UTC-wall-clock (12:34 MSK превращается в
09:34); `Decimal(38,10)` → `ClickHouseDecimal`, хвостовые нули теряются;
`FixedString` → `ab\0\0`; параметр `Utc` 12:34 → 15:34 MSK, `Unspecified` 12:34
→ 12:34.

**Следствие:** существующий `StageValueFormatter` недостаточен: он форматирует
`DateTime` всегда с временем и не умеет массивы. TASK-033 расширяет форматтер
или добавляет ClickHouse-специфичный слой. `ClickHouseTypes.cs` по-прежнему
отклоняет `Array(T)`, поэтому режим списка не должен опираться на массивы.

### D8. JOIN и NULL

**Решение:** для истории организации — `ASOF LEFT JOIN` с
`k.p_inn = o.inn AND k.p_date >= o.valid_from`; для отчётов по спискам включать
`join_use_nulls = 1`; всегда задавать `ORDER BY` по `row_id`.

**Основание:** 3.8: `ASOF` дал ровно 100 000 строк и 100 000 совпадений; обычный
`LEFT JOIN` размножил 10 ключей в 100 строк; без `ORDER BY` порядок на практике
совпал, но не гарантирован.
3.9: при `join_use_nulls=0` отсутствующая организация даёт `''`/`1970-01-01`,
при `1` — `NULL`.

**Следствие:** TASK-034 формирует SQL списка по шаблону `ASOF`; writer должен
различать `DBNull` и пустую строку. Если бизнес-требование — «пусто» вместо
`NULL`, это решается на уровне отчёта, а не глобальной настройки.

### D9. Лимиты, ошибки и платформа

**Решение:** лимиты задавать на пользователе, при необходимости переопределять
на запрос; в журнал писать код и первую строку ошибки; значения параметров
редактировать; клиент — без `snappy` и без JSON/compression-настроек для
`readonly=1`; форматирование — инвариантное к культуре; SQL-файлы — UTF-8 BOM/CRLF
допустимы.

**Основание:** 3.10: коды 159/241/396 и переопределение `max_threads` под
`readonly=2`; 3.11: 2 строки, без stack trace, эхо SQL, утечка значения в 457;
3.13: `ru-RU` не влияет на чтение/параметры, BOM/CRLF разбираются.

**Следствие:** TASK-031/034 добавляют маппинг кодов в сообщения и redaction;
отдельной ветки для Windows/Linux не нужно — 3.13 прошёл на обеих ОС.

## Что это значит для TASK-031…034

1. **TASK-031 (провайдер).** Подключение через `ClickHouse.Driver` 1.5.0;
   `readonly=2`, `UseSession=true`, `UseCompression=true` (кроме `readonly=1`);
   `QueryId` на каждый запрос; отдельный `session_id` на отчёт.
2. **TASK-032 (выполнение и параметры).** Списки — только temp-таблица + бинарная
   вставка; параметры — `ClickHouseParameterCollection`; параметризованные view
   допустимы; для `readonly=1` клиент не должен слать JSON/compression-настройки.
3. **TASK-033 (типы и writer).** Маппинг по `GetDataTypeName`; `Date` — как дата;
   `DateTime` — с явной зоной; `ClickHouseDecimal`/`BigInteger` — в строку
   инвариантно; `FixedString` — trim NUL; массивы/Map/Tuple — явный формат.
4. **TASK-034 (списки и отмена).** `ASOF LEFT JOIN` + `ORDER BY row_id`;
   `join_use_nulls=1`; `KILL QUERY` по `QueryId` при отмене; лимиты и коды
   159/241/396 — в обработку ошибок.

## Ограничения

- Реальный сервер заказчика не проверялся: `SPIKE_CH_REAL` не задан, подмножество
  `real` не запускалось. Это остаётся обязательным шагом перед включением
  ClickHouse-провайдера в продукт.
- Linux проверен только для сценария 3.13 (платформа/культуры/BOM); остальные
  сценарии выполнялись на Windows.
- Замеры — на локальном Docker Desktop (32 ГБ RAM, Ryzen 7 5700X), не на
  оборудовании заказчика; абсолютные значения будут отличаться.
- Нет нагрузочного теста с несколькими параллельными отчётами и сессиями.
- Время чтения 1 млн строк включает форматирование в сценарии; это верхняя оценка.
- `demo.orgs` и списки ключей — синтетические; распределение ИНН/дат не повторяет
  реальные данные.
- `demo.types` изначально был `ENGINE = Memory` и обнулился после перезапуска
  Docker; в схеме заменён на `MergeTree`. Это же правило важно для продуктовых
  временных данных: `Memory`-таблицы не переживают рестарт сервера.

## Ссылки

- Драйвер 1.5.0: <https://github.com/ClickHouse/clickhouse-cs/releases/tag/1.5.0>
- Типы и чтение `DateTime` в драйвере:
  <https://github.com/ClickHouse/clickhouse-cs/blob/1.5.0/docs/http.mdx>
- Исходник `AbstractDateTimeType.ToDateTime` (UTC-wall-clock при отсутствии зоны):
  <https://github.com/ClickHouse/clickhouse-cs/blob/1.5.0/ClickHouse.Driver/Types/AbstractDateTimeType.cs#L147-L158>
- `InsertOptions.BatchSize` (100 000 по умолчанию):
  <https://github.com/ClickHouse/clickhouse-cs/blob/1.5.0/ClickHouse.Driver/InsertOptions.cs>
- Настройки ClickHouse (`readonly`, `max_execution_time`, `max_memory_usage`,
  `max_result_rows`, `max_result_bytes`, `join_use_nulls`):
  <https://clickhouse.com/docs/operations/settings/settings>
- HTTP-лимиты (`http_max_uri_size`, `http_max_field_value_size`, `http_max_fields`):
  <https://clickhouse.com/docs/operations/server-configuration-parameters/settings#http_max_uri_size>