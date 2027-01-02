DROP TABLE hvac_readings;
DROP TABLE hvac_devices;
DROP TABLE thermostat_settings;
DELETE FROM SchemaMigrations WHERE Version = '20270101210000';
