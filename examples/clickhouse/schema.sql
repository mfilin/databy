-- Демо-схема для examples/clickhouse.
-- Это не routine-файл отчёта: запрос отчёта лежит в sales_by_cities.sql.
-- Выполнить один раз в ClickHouse перед запуском примера.

CREATE DATABASE IF NOT EXISTS reports;

CREATE DATABASE IF NOT EXISTS demo;

CREATE TABLE IF NOT EXISTS reports.demo_sales
(
    sold_at    Date,
    product    String,
    category   String,
    quantity   UInt32,
    unit_price Decimal(18, 2),
    region     String
)
ENGINE = MergeTree
ORDER BY (sold_at, region);

INSERT INTO reports.demo_sales VALUES
    ('2026-10-01', 'Ноутбук Pro',        'Электроника', 2, 89990, 'Москва'),
    ('2026-10-02', 'Мышь беспроводная',  'Аксессуары',  8,  2490, 'Казань'),
    ('2026-10-03', 'Монитор 27',         'Электроника', 3, 32990, 'Москва'),
    ('2026-10-04', 'Клавиатура',         'Аксессуары',  5,  5990, 'Санкт-Петербург'),
    ('2026-10-05', 'Док-станция',        'Аксессуары',  2, 12990, 'Казань'),
    ('2026-10-06', 'Наушники',           'Электроника', 4, 11990, 'Москва'),
    ('2026-10-07', 'Веб-камера',         'Электроника', 6,  7990, 'Санкт-Петербург'),
    ('2026-10-08', 'Кресло офисное',     'Мебель',      1, 28990, 'Москва'),
    ('2026-10-09', 'Стол рабочий',       'Мебель',      2, 45990, 'Казань'),
    ('2026-10-10', 'Коврик для мыши',    'Аксессуары', 12,   790, 'Санкт-Петербург');

-- Организации для отчётов по списку: у ИНН 7736050003 две версии записи.
DROP TABLE IF EXISTS demo.orgs;

CREATE TABLE demo.orgs
(
    inn        String,
    name       String,
    status     LowCardinality(String),
    valid_from Date,
    valid_to   Date
)
ENGINE = MergeTree
ORDER BY (inn, valid_from);

INSERT INTO demo.orgs VALUES
    ('7707083893', 'ООО "Ромашка"',      'active',      toDate('2020-01-01'), toDate('9999-12-31')),
    ('500100732259', 'ИП Иванов',        'active',      toDate('2021-01-01'), toDate('9999-12-31')),
    ('7736050003', 'АО "Вектор"',        'active',      toDate('2019-01-01'), toDate('2024-01-01')),
    ('7736050003', 'АО "Вектор"',        'liquidating', toDate('2024-01-01'), toDate('9999-12-31')),
    ('5047000001', 'ООО "Закат"',        'closed',      toDate('2018-01-01'), toDate('2022-01-01'));
