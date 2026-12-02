-- 10 млн строк: 1 млн организаций x 10 версий записи.
-- Генерируется на сервере, по сети данные не передаются и в репозиторий не попадают.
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

INSERT INTO demo.orgs
SELECT
    leftPad(toString(number % 1000000), 10, '0') AS inn,
    concat('ООО "Организация ', toString(number % 1000000), '"') AS name,
    ['active', 'closed', 'liquidating'][toUInt8(number % 3) + 1] AS status,
    toDate('2016-01-01') + toIntervalDay(toUInt32(intDiv(number, 1000000) % 10) * 365) AS valid_from,
    toDate('9999-12-31') AS valid_to
FROM numbers(10000000);