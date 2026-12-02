-- Сценарий А: список ИНН и общая дата актуальности.
-- Внутренний ASOF JOIN: ключи без организации в результат не попадают
-- и получают в приложении статус «Не найдено».
-- ASOF требует колонку левой таблицы в условии неравенства, поэтому
-- общая дата добавляется колонкой в подзапросе.
SELECT
    k.row_id AS row_id,
    o.inn AS inn,
    o.name AS name,
    o.status AS status
FROM (
    SELECT row_id, p_inn, {p_asof:Date} AS asof_date
    FROM input_keys
) AS k
ASOF INNER JOIN demo.orgs AS o
    ON k.p_inn = o.inn AND k.asof_date >= o.valid_from
WHERE o.valid_to > k.asof_date
ORDER BY k.row_id