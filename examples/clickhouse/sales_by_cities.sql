SELECT
    region,
    sold_at,
    product,
    quantity,
    quantity * unit_price AS total
FROM reports.demo_sales
WHERE sold_at BETWEEN {p_from:Date} AND {p_to:Date}
ORDER BY sold_at, product
LIMIT {p_limit:UInt64}
