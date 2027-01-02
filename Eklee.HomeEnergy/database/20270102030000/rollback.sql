DROP INDEX hvac_readings_account_history;
ALTER TABLE hvac_readings DROP COLUMN account_generation;
ALTER TABLE hvac_devices DROP COLUMN account_generation;
ALTER TABLE thermostat_settings DROP COLUMN account_generation;
DELETE FROM SchemaMigrations WHERE Version = '20270102030000';
