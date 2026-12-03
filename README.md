# Databy Reports

Прототип настольного клиента миграции отчётов Delphi → .NET/Avalonia по [`docs/TZ_migration_delphi_to_dotnet.docx`](docs/TZ_migration_delphi_to_dotnet.docx).

## Требования

- .NET 8 SDK (версии пакетов не меняются).
- PostgreSQL, доступный по строке подключения. Неявного подключения нет: без `DATABY_CONNECTION` и без `appsettings.local.json` приложение запускается, но запуск отчёта завершится ошибкой с инструкцией, где задать строку подключения.
- Linux: библиотеки для Avalonia/X11 и шрифтов. Для Debian/Ubuntu:

```bash
sudo apt-get update
sudo apt-get install -y libx11-6 libice6 libsm6 libfontconfig1 libfreetype6 \
  libxrandr2 libxi6 libxcursor1 libxinerama1 libgl1 libegl1 libxext6
```

Для запуска GUI на headless-сервере нужен X-сервер (например, `xvfb-run`).

## Установка

Логи (`logs/`), файл `appsettings.local.json` и каталог `catalog/` располагаются **рядом с исполняемым файлом**: приложение читает их из `AppContext.BaseDirectory`. Поэтому ставить программу нужно в каталог, где у пользователя есть право записи:

- Windows: `%LOCALAPPDATA%\Programs\Databy` (например, `C:\Users\<user>\AppData\Local\Programs\Databy`);
- Linux: `~/Databy` или `~/.local/opt/Databy`.

Установка в `C:\Program Files` и `/opt` **не поддерживается**: каталог доступен только на чтение, и приложение не сможет создавать `logs/` и `appsettings.local.json`.

Установка:

1. Опубликуйте сборку (см. «Публикация») или распакуйте готовый архив.
2. Скопируйте содержимое `publish/<rid>` в выбранный каталог.
3. При необходимости создайте рядом с исполняемым файлом `appsettings.local.json` (см. «Подключения»).
4. Запустите `Databy.Reports.exe` (Windows) или `./Databy.Reports` (Linux).

Обновление: остановите приложение, замените файлы сборки, сохранив `logs/`, `appsettings.local.json` и `catalog/`.

## Подключения

Приложение поддерживает несколько именованных подключений. Они описываются в `appsettings.local.json` рядом с исполняемым файлом (`AppContext.BaseDirectory`):

```json
{
  "Connections": {
    "main": {
      "Type": "postgres",
      "ConnectionString": "Host=localhost;Port=5432;Database=db1;Username=db1;Password=..."
    },
    "ch": {
      "Type": "clickhouse",
      "ConnectionString": "Host=localhost;Port=8123;Protocol=http;Database=default;Username=default;Password=..."
    }
  },
  "DefaultConnection": "main"
}
```

- `Type` и `ConnectionString` обязательны для каждого подключения.
- `Type` сравнивается без учёта регистра, допустимы `postgres` и `clickhouse`.
- Имя подключения начинается с буквы и содержит только буквы, цифры, `_` и `-`; имена сравниваются без учёта регистра.
- `DefaultConnection` задаёт подключение по умолчанию. Если он не указан, используется `main`, иначе единственное подключение. Если подключений несколько и `main` среди них нет, при запуске отчёта появится ошибка «Не задано подключение по умолчанию».
- Отчёт выбирает подключение через `source` в YAML; без `source` используется подключение по умолчанию. `source` — имя из секции `Connections` (без учёта регистра). Неизвестный `source` завершается ошибкой со списком известных имён.
- ClickHouse-отчёты выполняются через тот же интерфейс, что и PostgreSQL: обычные `kind: query` и `kind: view`, а также отчёты по списку значений (`kind: query` + секция `input`).

### Переменные окружения

Приоритет (сверху вниз):

1. `DATABY_CONNECTION_<ИМЯ>` — строка подключения для уже описанного подключения. Имя переводится в верхний регистр, все символы кроме букв и цифр заменяются на `_`: для `ch-main` это `DATABY_CONNECTION_CH_MAIN`. Тип берётся из файла. Для неописанного подключения переменная игнорируется.
2. `DATABY_CONNECTION` — строка подключения по умолчанию. Если в файле подключения по умолчанию нет, создаётся `main` типа `postgres`.
3. Значение из `appsettings.local.json`.

Если два имени после нормализации дают одну переменную (`a-b` и `a_b`), загрузка настроек завершается ошибкой.

### Совместимость со старой настройкой

Старое поле `ConnectionString` в `appsettings.local.json` и переменная `DATABY_CONNECTION` описывают подключение `main` типа `postgres`. Если в `Connections` уже есть `main`, старое поле на него не влияет. Старые установки продолжают работать без изменений.

Строки подключения и пароли никогда не попадают в логи, сообщения об ошибках и `ToString()`.

Примеры сообщений:

- `Подключение 'ch2' не настроено. Известные подключения: main, ch. Опишите его в секции Connections ... или задайте строку в переменной DATABY_CONNECTION_CH2.`

При `dotnet run`/`dotnet build` файл `appsettings.local.json` читается из каталога сборки (`build/Databy.Reports/Debug/net8.0/`); он копируется туда из `src/Databy.Reports/appsettings.local.json` (файл исключён из Git).

Демо-данные (если база пустая):

```bash
psql -h localhost -U db1 -d db1 -f db/demo.sql
```

## Сборка и запуск

```bash
dotnet build Databy.Reports.sln
dotnet run --project src/Databy.Reports
```

Все проекты собираются в корневую папку `build/<ИмяПроекта>/` (задаётся в `Directory.Build.props` через `$([MSBuild]::NormalizeDirectory(...))`, поэтому путь одинаков на Windows и Linux).

Готовые сборки после `dotnet build`:

- Windows: `build\Databy.Reports\Debug\net8.0\Databy.Reports.exe`
- Linux: `./build/Databy.Reports/Debug/net8.0/Databy.Reports`

## Колонки отчёта

Набор и порядок колонок берутся из ответа процедуры (порядок БД). В YAML описываются только скрытие и оформление; колонку, не упомянутую в YAML, показывать не нужно — она появится автоматически.

```yaml
result:
  hide: [internal_id, "ОГРН"]
  columns:
    name_: { title: Краткое наименование }
```

- `result.hide` — список имён колонок из БД, которые нужно скрыть (сравнение точное, с учётом регистра, пробелов и кириллицы).
- `result.columns.<имя>.hidden: true` — равнозначный способ скрыть колонку.
- `title` и `format` задаются только для видимых колонок; без `title` заголовок равен имени колонки.
- Если в `hide` указано имя, которого нет в результате, пишется предупреждение в лог, отчёт продолжает работать.
- Если скрыты все колонки, запуск завершается ошибкой «Все колонки скрыты в YAML отчёта», файл не создаётся.

Правила одинаково применяются к таблице на экране и к экспорту (XLSX и CSV).

## Отчёты по списку значений

Отчёт может принимать на вход список значений (например, список ИНН). Контракт описывается необязательной секцией `input`; отчёты без неё работают как обычно.

```yaml
code: org.by_inn
title: Организации по списку ИНН
routine: { name: reports.fn_orgs_by_inn, kind: function, timeout_sec: 600 }
parameters:                     # обычные параметры отчёта
  - { name: p_asof, type: date, label: Дата, required: true, default: today }
input:                          # описание списка значений
  label: Список ИНН             # по умолчанию «Список значений»
  max_rows: 1000000             # по умолчанию и максимум 1 000 000
  batch_size: 100000            # по умолчанию 100 000, 1..max_rows
  row_id_parameter: p_row_id    # параметр-массив идентификаторов строк
  result_key: row_id            # колонка результата для сопоставления строк
  status_column: "Статус поиска"# по умолчанию «Статус поиска», не равен result_key
  columns:                      # обязательна хотя бы одна колонка
    - { name: p_inn,  type: string, label: ИНН,  required: true }
    - { name: p_date, type: date,   label: Дата, required: true }
```

Правила загрузчика:

- `columns` непустой; имена колонок и `row_id_parameter` — идентификаторы (`^[a-zA-Z_][a-zA-Z0-9_]*$`);
- имена колонок уникальны и не совпадают с именами обычных `parameters`;
- `result_key` не пуст, `status_column` не равен `result_key`;
- типы колонок: `string`, `int`, `decimal`, `date`, `bool`;
- `1 ≤ batch_size ≤ max_rows`, `1 ≤ max_rows ≤ 1 000 000`;
- `routine.kind` — `function` (PostgreSQL) или `query` (ClickHouse; для `query` SQL-файл обязателен).

Нарушение любого правила — ошибка файла: отчёт не попадает в каталог, остальные отчёты загружаются. PostgreSQL выполняет `function` с массивами ключей; ClickHouse выполняет `query` через временную таблицу `input_keys` (см. [Списки на ClickHouse](#списки-на-clickhouse)).

## SQL-файлы каталога (`kind: query`)

Для ClickHouse-отчётов текст запроса может лежать в `.sql`-файле каталога:

```yaml
code: finance.revenue_ch
title: Выручка
source: ch
routine: { kind: query, file: finance/revenue.sql, timeout_sec: 300 }
parameters:
  - { name: p_from, type: date, required: true, default: month_start }
  - { name: p_sum, type: decimal, db_type: "Decimal(18,2)" }
```

Правила загрузчика:

- `file` — относительный путь от корня каталога; только `.sql`, UTF-8, не более 256 КБ; абсолютные пути, `..`, `:` и ссылки за пределы корня отклоняются;
- ровно один оператор `SELECT` или `WITH`, допускается одна завершающая `;`; `INSERT/ALTER/DROP/...`, `FORMAT`, `SETTINGS`, `INTO OUTFILE` и табличные функции `url/file/s3/remote/...` отклоняются;
- изменяемые значения — только через плейсхолдеры `{имя:Тип}`; набор имён должен совпадать с `parameters`;
- `db_type` задаёт точный тип ClickHouse; без него используются значения по умолчанию: `date` → `Date`, `int` → `Int64`, `decimal` → `Decimal(18,2)`, `string` → `String`, `bool` → `Bool`;
- для отчётов с секцией `input` имя `input_keys` зарезервировано;
- SHA-256 содержимого файла сохраняется в описании отчёта и попадает в журнал запуска.

Проверки приложения — вторая линия защиты; основная — права пользователя ClickHouse. Выполнение `kind: query` подключено: SQL уходит драйверу с типизированными параметрами, уникальным `QueryId` и серверным таймаутом (см. раздел [ClickHouse](#clickhouse)).

### Представления (`kind: view`)

Параметризованное представление ClickHouse вызывается по имени:

```yaml
code: finance.sales_by_period_ch
title: Продажи по периодам
source: ch
routine: { kind: view, name: reports.v_sales_by_period, timeout_sec: 60 }
parameters:
  - { name: p_from, type: date, db_type: Date, required: true }
  - { name: p_to,   type: date, db_type: Date, required: true }
```

- `routine.name` — строго `база.представление`; `routine.file` для `kind: view` не используется;
- перед запуском приложение читает `system.tables` и проверяет, что объект существует и имеет движок `View`;
- набор плейсхолдеров `{имя:Тип}` берётся из определения представления; каждый плейсхолдер должен быть описан в `parameters`, а каждый параметр — использоваться в представлении;
- итоговый запрос имеет вид `SELECT * FROM база.представление(p_from = {p_from:Date}, ...)`; значения по-прежнему передаются только через параметры драйвера;
- `db_type` допустим и для `kind: query`, и для `kind: view`; для `kind: function` отчёт ClickHouse завершается ошибкой «вид вызова не поддерживается».

## ClickHouse

Отчёты ClickHouse подключаются по HTTP (порт по умолчанию `8123`) и запускаются из того же интерфейса, что и PostgreSQL. Поддерживаются обычные отчёты `kind: query` и `kind: view`, а также отчёты по списку значений на `kind: query`.

```json
{
  "Connections": {
    "ch": {
      "Type": "clickhouse",
      "ConnectionString": "Host=clickhouse.example;Port=8123;Protocol=http;Database=reports;Username=databy_ro;Password=..."
    }
  }
}
```

### Пользователь и права

Приложению нужен отдельный пользователь только на чтение. Суперпользователь ClickHouse используется один раз при инициализации базы, приложению он не нужен.

```sql
CREATE USER databy_ro IDENTIFIED WITH plaintext_password BY '...'
SETTINGS readonly = 2,
         max_execution_time = 60,
         max_memory_usage = 4000000000,
         max_result_rows = 1000000,
         max_result_bytes = 1000000000;

GRANT SELECT ON reports.* TO databy_ro;
GRANT SELECT ON demo.* TO databy_ro;              -- таблицы, которые читают отчёты
GRANT SELECT ON system.processes TO databy_ro;   -- нужно для KILL QUERY при отмене
GRANT CREATE TEMPORARY TABLE ON *.* TO databy_ro; -- нужно отчётам по списку
```

Рекомендуемый профиль — `readonly = 2`: он разрешает менять `max_execution_time`, `join_use_nulls` и создавать временные таблицы. Для `readonly = 2` клиент включает gzip (`AcceptEncoding = gzip`); snappy не используется.

Для `readonly = 1` клиент создаётся с профилем `Compression=false; JsonReadMode=None; JsonWriteMode=None` и не передаёт `max_execution_time`. На ClickHouse 25.9 такой профиль работает. На 26.8 драйвер `ClickHouse.Driver` 1.5.0 всё равно отправляет `enable_http_compression`, который `readonly = 1` запрещает (код 164), поэтому для новых серверов используйте `readonly = 2`.

### Выполнение

- каждому запросу выдаётся уникальный `QueryId` вида `databy-<guid>`;
- `routine.timeout_sec` передаётся как `max_execution_time`, HTTP-таймаут клиента — `timeout_sec + 15` секунд;
- при отмене пользователем и при клиентском таймауте выполняется отдельный короткий `KILL QUERY WHERE query_id = '...' SYNC` с таймаутом около 10 секунд; ошибка KILL только пишется в лог и не подменяет исходную отмену;
- после отмены временный stage-файл удаляется;
- результат читается потоково; в предпросмотр попадает не более 5000 строк, полное число строк сохраняется;
- пустой результат сохраняет колонки без строк; `result.hide`, заголовки и форматы колонок применяются на этапе экспорта, как для PostgreSQL.

### Списки на ClickHouse

Отчёты по списку на ClickHouse используют только `routine.kind: query`: представления не подходят, потому что временная таблица HTTP-сессии в них не видна.

1. На каждый запуск открывается отдельная HTTP-сессия (`UseSession`, уникальный `session_id`). Время её жизни задаётся параметром `session_timeout` как `timeout_sec + 30` секунд, но не меньше 60 секунд и не больше серверного `max_session_timeout`; если серверный максимум меньше нужного, отчёт завершается понятной ошибкой. Нужен пользователь с `readonly = 2` и правом `CREATE TEMPORARY TABLE`, иначе отчёт завершается сообщением «Для отчётов по списку нужен пользователь ClickHouse с readonly = 2 и правом CREATE TEMPORARY TABLE». В сессии создаётся `CREATE TEMPORARY TABLE input_keys (row_id UInt32, <ключевые колонки>)`; имена ключевых колонок берутся из `input.columns[].name`, типы — из YAML (`date` → `Date`, `int` → `Int64`, `decimal` → `Decimal(18,2)`, `string` → `String`, `bool` → `Bool`), для необязательных колонок добавляется `Nullable(...)`.
2. Корректные строки списка (без `__error`) вставляются последовательно порциями `batch_size` через `InsertBinaryAsync`. Пустое необязательное значение передаётся как `NULL`. Пока идёт загрузка, прогресс показывает, сколько ключей уже загружено.
3. Один раз выполняется SQL-файл отчёта. Предварительно проверяется, что он содержит токен `input_keys` вне строк и комментариев; иначе ошибка «SQL отчёта '...' не использует таблицу input_keys». `join_use_nulls = 1` включается приложением. Если корректных строк нет, запрос всё равно выполняется с пустой `input_keys`, чтобы получить схему результата. Код 60 после успешной загрузки ключей трактуется как закрывшаяся сессия: сообщение рекомендует увеличить `timeout_sec` или `max_session_timeout`.
4. Результат читается потоком и сливается с исходным списком порциями `batch_size`: в памяти только текущая порция и одна строка опережающего чтения. Строки без результата получают статус «Не найдено», строки с ошибкой ввода — «Ошибка во входных данных: причина», несколько строк БД на один ключ дают несколько строк результата (1:N).
5. В `finally` той же сессией выполняется `DROP TEMPORARY TABLE IF EXISTS input_keys`. Ошибки очистки только логируются; значения ключей в логи и сообщения не попадают.

Шаблон SQL-файла:

```sql
SELECT
    k.row_id AS row_id,
    o.inn AS inn,
    o.name AS name,
    o.status AS status
FROM input_keys AS k
ASOF INNER JOIN demo.orgs AS o
    ON k.p_inn = o.inn AND k.p_dt >= o.valid_from
WHERE o.valid_to > k.p_dt
ORDER BY k.row_id
```

Если дата актуальности общая для всего списка (обычный параметр отчёта),
используйте обычный внутренний `JOIN` с подзапросом `argMax` — так сделан пример
`orgs_by_inn.sql`:

```sql
SELECT
    k.row_id AS row_id,
    o.inn AS inn,
    o.name AS name,
    o.status AS status
FROM input_keys AS k
INNER JOIN (
    SELECT
        inn,
        argMax(name, valid_from) AS name,
        argMax(status, valid_from) AS status,
        argMax(valid_to, valid_from) AS valid_to
    FROM demo.orgs
    WHERE valid_from <= {p_asof:Date}
    GROUP BY inn
) AS o
    ON k.p_inn = o.inn
WHERE o.valid_to > {p_asof:Date}
ORDER BY k.row_id
```

Правила:

- SQL обязан содержать `input_keys` вне строк и комментариев, иначе отчёт завершается ошибкой «SQL отчёта '...' не использует таблицу input_keys»;
- SQL обязан завершаться `ORDER BY row_id` по возрастанию (допустимы дополнительные ключи сортировки после `row_id`: `ORDER BY k.row_id, o.name`); без этого или при `DESC` отчёт завершается ошибкой контракта;
- используйте внутренний `ASOF JOIN`/`JOIN`: ненайденные ключи не возвращаются и получают в приложении статус «Не найдено»;
- `row_id` возвращается из `input_keys` без изменений; чужой или убывающий `row_id` — ошибка контракта без вывода значения ключа;
- `join_use_nulls = 1` уже включён, поэтому отсутствующие поля `LEFT JOIN` приходят как `NULL`; для списков предпочтительнее внутреннее соединение;
- имена `input_keys` в отчёте с секцией `input` зарезервированы.

Готовые примеры: `examples/clickhouse/orgs_by_inn.*` (общая дата, `argMax`) и `examples/clickhouse/orgs_by_inn_date.*` (дата в каждой строке, `ASOF JOIN`). В обоих используется внутреннее соединение и `ORDER BY k.row_id`.

### Форматирование значений

| Тип ClickHouse | Значение в stage и предпросмотре |
|---|---|
| `Date`, `Date32` | `yyyy-MM-dd` |
| `DateTime`, `DateTime64` | как на сервере, включая точность `DateTime64` |
| `DateTime` с явной зоной | не преобразуется, выводится местное время зоны |
| `DateTime` без зоны | UTC-значение переводится в зону сервера (`SELECT timezone()`) |
| `Decimal`, `Float32/64` | инвариантная запись, без зависимости от локали |
| `Int128/256`, `UInt128/256` | десятичная строка (без потери точности) |
| `Nullable(T)` | `NULL` показывается пустым; в stage используется маркер `\N`, при экспорте — пустая ячейка |
| `LowCardinality(T)`, `Enum8/16` | значение; для enum — имя варианта |
| `FixedString(N)` | строка без хвостовых `\0` |
| `Bool` | `True` / `False` |
| `UUID`, `IPv4`, `IPv6`, `String` | строка |
| `Array`, `Map`, `Tuple` | JSON |
| тип без правила | понятная ошибка с названием типа |

В XLSX целые типы (`Int8`…`Int64`, `UInt8`…`UInt32`, а также `UInt64` в пределах точности) записываются числовыми ячейками с форматом `0` — без разделителей групп разрядов. `UInt64` больше 2<sup>53</sup> записывается текстом: Excel хранит числа с двойной точностью, и такое значение потеряло бы точность. CSV всегда содержит исходное значение без изменений.

Неизвестная часовая зона сервера — ошибка, а не молчаливое смещение времени. Общий `StageValueFormatter` PostgreSQL не меняется: правила ClickHouse живут в отдельном слое.

### Ошибки

| Код | Сообщение |
|---|---|
| 159 | превышено время выполнения |
| 241 | недостаточно памяти |
| 396 | превышен лимит строк или байт |
| 164 | пользователь работает в режиме только чтения |
| 497 | недостаточно прав |
| 60 | таблица или представление не найдены |
| 456 | не задан параметр запроса |
| 394 | запрос отменён |

В лог попадают только код и первая строка сообщения сервера. SQL-эхо и значения параметров не логируются; для кода 457 первая строка тоже не пишется, потому что сервер вставляет в неё значение.

## Публикация

Windows (x64):

```powershell
dotnet publish src/Databy.Reports -c Release -r win-x64 --self-contained -o publish/win-x64
```

Linux (x64):

```bash
dotnet publish src/Databy.Reports -c Release -r linux-x64 --self-contained -o publish/linux-x64
```

Исполняемые файлы: `publish/win-x64/Databy.Reports.exe` и `publish/linux-x64/Databy.Reports` (на Linux выдайте право на запуск: `chmod +x publish/linux-x64/Databy.Reports`).

## Логи и аудит

Каталог `logs/` создаётся автоматически рядом с исполняемым файлом.

- `logs/databy-YYYYMMDD.log` — общий журнал приложения.
- `logs/audit-YYYYMMDD.log` — аудит запусков отчётов.

В аудит попадают: учётная запись ОС (`DOMAIN\User` на Windows), код и название отчёта, параметры запуска, результат (`started`, `succeeded`, `failed`, `canceled`), количество строк и длительность. Для ошибок также пишется тип и текст исключения. Общий журнал хранится 30 дней, аудит — 90 дней.

Пока локальная авторизация не реализована, пользователь определяется по учётной записи ОС. Для перехода на авторизацию приложения достаточно заменить реализацию `ICurrentUser`.

## Тесты

- `tests/Tests.Unit` — каталог и экспорт (T1), запускается на Windows и Linux.
- `tests/Tests.Integration` — PostgreSQL и ClickHouse в Testcontainers (T2), требует Docker. ClickHouse-набор: `dotnet test tests/Tests.Integration --filter "Category=T2&Source=ClickHouse"`, версия образа задаётся переменной `CLICKHOUSE_TEST_VERSION` (по умолчанию 25.9).
- команды и покрытие: [tests/README.md](tests/README.md).

## Архитектура

Приложение использует MVVM и внедрение зависимостей (`Microsoft.Extensions.DependencyInjection`).

- `src/Databy.Reports/Composition/ServiceRegistration.cs` — регистрация сервисов и ViewModel.
- `src/Databy.Reports/Services/` — конфигурация, каталог, PostgreSQL-запросы, экспорт, диалоги и аудит (`IApplicationSettings`, `IReportCatalogService`, `IReportQueryService`, `IReportExportService`, `IFileDialogService`, `ICurrentUser`, `IReportAuditService`).
- `src/Databy.Reports/ViewModels/` — `MainWindowViewModel`, `ReportTabViewModel`, `CatalogNode`, `ReportColumnViewModel` на `CommunityToolkit.Mvvm`.
- `src/Databy.Reports/Views/MainWindow.axaml` — светлый интерфейс: Header, Body (левое дерево каталога, вкладки и таблица с пагинацией, правая панель фильтров), StatusBar.

## Состав

- `src/Databy.Reports` — Avalonia UI, сервисы каталога/БД/экспорта и MVVM-слой.
- `catalog/` — YAML-каталог и демо-отчёты.
- `db/demo.sql` — таблица, тестовые продажи и функции отчётов.
- `tests/db/init.sql` — синтетическая схема и функции для интеграционных тестов.
- `docs/` — техническое задание.

Приложение пока не реализует полную локальную авторизацию и роли, зависимые справочники, schema JSON и потоковый XLSX с контролем памяти. Аудит запусков отчётов уже пишется в `logs/audit-YYYYMMDD.log`, но использует учётную запись ОС, а не пользователя приложения.