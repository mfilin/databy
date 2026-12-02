-- Необязательный сброс без пересоздания схемы.
DROP TABLE IF EXISTS demo.orgs;

DROP TABLE IF EXISTS demo.types;

DROP TABLE IF EXISTS reports.demo_sales;

DROP VIEW IF EXISTS reports.v_sales_by_cities;

DROP DATABASE IF EXISTS demo;

DROP DATABASE IF EXISTS reports;