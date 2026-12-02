-- Инициализация локального спайка. Выполняется суперпользователем spike_admin.
-- Каждый оператор отделён строкой с одной точкой с запятой.

CREATE DATABASE IF NOT EXISTS reports;

CREATE DATABASE IF NOT EXISTS demo;

DROP VIEW IF EXISTS reports.v_sales_by_cities;

DROP TABLE IF EXISTS reports.demo_sales;

DROP TABLE IF EXISTS demo.types;

CREATE TABLE reports.demo_sales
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
    ('2026-10-08', 'Кресло офисное',     'Мебель',      1, 24990, 'Москва');

-- Матрица типов: одна строка, чтобы снять фактическое представление
-- каждого типа в ClickHouse.Driver и правила форматирования для stage/xlsx.
CREATE TABLE demo.types
(
    id       UInt8,
    d        Date,
    d32      Date32,
    dt_msk   DateTime('Europe/Moscow'),
    dt64_msk DateTime64(3, 'Europe/Moscow'),
    dec18    Decimal(18, 2),
    dec38    Decimal(38, 10),
    f32      Float32,
    f64      Float64,
    i8       Int8,
    i64      Int64,
    u64      UInt64,
    i128     Int128,
    u256     UInt256,
    nstr     Nullable(String),
    nint     Nullable(Int32),
    lc       LowCardinality(String),
    en       Enum8('alpha' = 1, 'beta' = 2),
    fs       FixedString(4),
    s        String,
    u        UUID,
    ip4      IPv4,
    ip6      IPv6,
    b        Bool,
    arr      Array(Int32),
    m        Map(String, Int32),
    tup      Tuple(Int32, String)
)
ENGINE = MergeTree
ORDER BY id;

INSERT INTO demo.types VALUES
(
    1,
    '2026-10-01',
    '2026-10-01',
    '2026-10-01 12:34:56',
    '2026-10-01 12:34:56.789',
    toDecimal64('1234567890.12', 2),
    toDecimal128('12345678901234567890.1234567890', 10),
    toFloat32(1.5),
    toFloat64(2.25),
    toInt8(-8),
    toInt64(-9223372036854775808),
    toUInt64('18446744073709551615'),
    toInt128('-170141183460469231731687303715884105727'),
    toUInt256('115792089237316195423570985008687907853269984665640564039457584007913129639935'),
    NULL,
    NULL,
    'low-cardinality',
    'beta',
    'ab',
    'строка',
    '550e8400-e29b-41d4-a716-446655440000',
    '192.168.1.1',
    '2001:db8::1',
    true,
    [1, 2, 3],
    map('a', 1, 'b', 2),
    tuple(7, 'seven')
);

-- Параметризованное представление для сценария 3.5.
CREATE VIEW reports.v_sales_by_cities AS
SELECT
    region,
    sold_at,
    product,
    quantity,
    quantity * unit_price AS total
FROM reports.demo_sales
WHERE sold_at BETWEEN {p_from:Date} AND {p_to:Date};

-- Пользователи создаются SQL, а не users.xml: пользователей из users.xml
-- нельзя менять через GRANT (ACCESS_STORAGE_READONLY).
DROP USER IF EXISTS spike_ro2;

DROP USER IF EXISTS spike_ro1;

CREATE USER spike_ro2
IDENTIFIED WITH plaintext_password BY 'spike_ro2'
SETTINGS readonly = 2,
         max_execution_time = 60,
         max_memory_usage = 4000000000,
         max_result_rows = 1000000,
         max_result_bytes = 1000000000;

CREATE USER spike_ro1
IDENTIFIED WITH plaintext_password BY 'spike_ro1'
SETTINGS readonly = 1,
         max_execution_time = 60,
         max_memory_usage = 4000000000,
         max_result_rows = 1000000,
         max_result_bytes = 1000000000;

-- Права: только SELECT на нужные объекты. Временные таблицы разрешает readonly = 2.
GRANT CREATE TEMPORARY TABLE ON *.* TO spike_ro2;

GRANT CREATE TEMPORARY TABLE ON *.* TO spike_ro1;

GRANT SELECT ON reports.* TO spike_ro2;

GRANT SELECT ON demo.* TO spike_ro2;

GRANT SELECT ON system.settings TO spike_ro2;

GRANT SELECT ON system.processes TO spike_ro2;

GRANT SELECT ON system.query_log TO spike_ro2;

GRANT SELECT ON reports.* TO spike_ro1;

GRANT SELECT ON demo.* TO spike_ro1;

GRANT SELECT ON system.settings TO spike_ro1;

GRANT SELECT ON system.processes TO spike_ro1;

GRANT SELECT ON system.query_log TO spike_ro1;