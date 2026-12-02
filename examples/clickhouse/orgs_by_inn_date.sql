-- Сценарий Б: у каждой строки списка своя дата актуальности.
-- Внутренний ASOF JOIN выбирает последнюю версию организации на эту дату.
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