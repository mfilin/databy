-- Сценарий А: список ИНН и общая дата актуальности.
-- Внутренний JOIN с подзапросом argMax: для каждого ИНН берётся последняя
-- версия организации, начавшаяся не позже {p_asof:Date}. Ключи без организации
-- в результат не попадают и получают в приложении статус «Не найдено».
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