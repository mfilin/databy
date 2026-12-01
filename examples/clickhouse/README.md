# Пример ClickHouse-отчёта

Каталог из двух файлов:

- `sales_by_cities.yml` — конфиг отчёта (`routine.kind: query`);
- `sales_by_cities.sql` — параметризованный `SELECT`, который выполняет отчёт.

Дополнительно:

- `schema.sql` — демо-таблица и данные для проверки (не является routine-файлом);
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

## Подготовка данных

Выполните `schema.sql` один раз:

```bash
clickhouse-client --multiquery < examples/clickhouse/schema.sql
```

## Проверка каталога

Загрузите каталог `examples/clickhouse` приложением или тестом. Ожидается один
отчёт `ch.sales_by_cities` без ошибок каталога.

Параметры:

| Параметр  | YAML-тип | Тип ClickHouse | По умолчанию |
|-----------|----------|----------------|--------------|
| `p_from`  | `date`   | `Date`         | `month_start` |
| `p_to`    | `date`   | `Date`         | `today` |
| `p_limit` | `int`    | `UInt64`       | `1000` |

## Ограничения

- Выполнение `kind: query` пока не подключено: каталог принимает и проверяет
  SQL-файл, но запуск отчёта завершается понятной ошибкой до реализации
  ClickHouse-сервиса.
- Массивы в параметрах не поддерживаются. Для отчётов по списку зарезервировано
  имя `input_keys`; их выполнение появится вместе с ClickHouse-сервисом.
- В SQL-файле разрешён ровно один `SELECT`/`WITH`; `INSERT`, `ALTER`, `DROP`,
  `FORMAT`, `SETTINGS`, `INTO OUTFILE` и табличные функции `url/file/s3/...`
  отклоняются при загрузке каталога.
