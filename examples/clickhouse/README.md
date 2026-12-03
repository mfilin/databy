# Примеры ClickHouse-отчётов

Каталог содержит обычный отчёт и два отчёта по списку значений:

- `sales_by_cities.yml` + `sales_by_cities.sql` — обычный `SELECT` с параметрами;
- `orgs_by_inn.yml` + `orgs_by_inn.sql` — список ИНН и общая дата актуальности;
- `orgs_by_inn_date.yml` + `orgs_by_inn_date.sql` — список пар «ИНН + дата», дата у каждой строки своя.

Дополнительно:

- `schema.sql` — демо-схемы `reports` и `demo`, таблицы и данные (не routine-файлы);
- `catalog.version` — версия каталога.

## Как это устроено

В ClickHouse нет хранимых процедур как в PostgreSQL, поэтому для ClickHouse-отчёта
используется `routine.kind: query`: текст запроса лежит в `.sql`-файле каталога,
а параметры подставляются через плейсхолдеры `{имя:Тип}`.

```yaml
source: ch                    # имя подключения из Connections
routine:
  kind: query
  file: sales_by_cities.sql   # путь относительно корня каталога
```

`file` всегда считается от корня каталога, а не от папки с YAML. Если переносите
отчёт в подпапку `catalog/sales/`, укажите, например,
`file: sales/sales_by_cities.sql`.

## Отчёты по списку

Для отчёта по списку в YAML добавляется секция `input`:

```yaml
input:
  label: Список ИНН
  max_rows: 1000000
  batch_size: 100000
  # Для ClickHouse не используется: row_id возвращается SQL-запросом.
  row_id_parameter: p_row_id
  result_key: row_id
  status_column: Статус поиска
  columns:
    - { name: p_inn, type: string, label: ИНН, required: true }
    - { name: p_dt, type: date, label: Дата, required: false }
```

Приложение создаёт в отдельной HTTP-сессии временную таблицу `input_keys`
с колонкой `row_id UInt32` и ключевыми колонками из `input.columns`
(`Nullable(...)` для необязательных), последовательно загружает в неё корректные
строки списка и один раз выполняет SQL-файл отчёта. Поэтому SQL должен ссылаться
на `input_keys` и возвращать `row_id` строкой результата:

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

Если дата общая для всего списка (параметр отчёта), используйте обычный
внутренний `JOIN` с подзапросом `argMax`: он выбирает последнюю версию каждой
организации на эту дату. Так сделан `orgs_by_inn.sql`:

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

Правила для SQL списка:

- SQL обязан содержать таблицу `input_keys` вне строк и комментариев, иначе отчёт
  завершается ошибкой «SQL отчёта ... не использует таблицу input_keys»;
- используйте **внутренний** `ASOF JOIN` или другой внутренний `JOIN`: ненайденные
  ключи не должны возвращаться — приложение само поставит им статус «Не найдено»;
- запрос обязан завершаться `ORDER BY row_id` по возрастанию: результат читается
  потоком и сливается с исходным списком порциями;
- `row_id` возвращается как есть (`k.row_id`), не суммируйте и не переставляйте его;
- `join_use_nulls = 1` приложение включает само; на него можно опираться, если
  в запросе есть `LEFT JOIN`, но для списков предпочтительнее внутреннее соединение;
- представления (`kind: view`) для списков не используются: временная таблица
  сессии в них не видна.

Файлы `orgs_by_inn.sql` и `orgs_by_inn_date.sql` — готовые шаблоны для обоих
сценариев. Первый использует общую дату `{p_asof:Date}`, второй — дату из строки
списка `k.p_dt`.

## Подключение

В `appsettings.local.json` должно быть подключение с именем `ch`:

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

Порт `8123` — HTTP-интерфейс ClickHouse, поэтому в строке подключения нужен
`Protocol=http`.

Для отчётов по списку пользователь ClickHouse должен иметь профиль
`readonly = 2` и право `CREATE TEMPORARY TABLE`:

```sql
GRANT CREATE TEMPORARY TABLE ON *.* TO ch_user;
GRANT SELECT ON demo.* TO ch_user;
GRANT SELECT ON reports.* TO ch_user;
```

С профилем `readonly = 1` отчёт по списку завершается сообщением «Для отчётов
по списку нужен пользователь ClickHouse с readonly = 2 и правом CREATE TEMPORARY
TABLE».

Время жизни HTTP-сессии задаётся приложением как `timeout_sec + 30` секунд,
но не меньше 60 секунд и не больше серверного `max_session_timeout`. Если
`max_session_timeout` меньше нужного значения, отчёт завершается понятной
ошибкой — увеличьте лимит пользователя или уменьшите `timeout_sec`. Ошибка
кода 60 после успешной загрузки ключей означает, что сессия закрылась раньше
времени: временная таблица исчезла, и нужно увеличить время жизни сессии.

## Подготовка данных

Выполните `schema.sql` один раз:

```bash
clickhouse-client --multiquery < examples/clickhouse/schema.sql
```

## Проверка каталога

Загрузите каталог `examples/clickhouse` приложением или тестом. Ожидаются три
отчёта без ошибок каталога: `ch.sales_by_cities`, `ch.orgs_by_inn`,
`ch.orgs_by_inn_date`.

## Ограничения

- Массивы в параметрах не поддерживаются — для списков используется `input_keys`.
- В SQL-файле разрешён ровно один `SELECT`/`WITH`; `INSERT`, `ALTER`, `DROP`,
  `FORMAT`, `SETTINGS`, `INTO OUTFILE` и табличные функции `url/file/s3/...`
  отклоняются при загрузке каталога.
- Имя `input_keys` зарезервировано для временной таблицы списка.