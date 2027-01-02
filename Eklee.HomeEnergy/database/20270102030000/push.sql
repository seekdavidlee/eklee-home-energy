ALTER TABLE thermostat_settings ADD COLUMN account_generation INTEGER NOT NULL DEFAULT 1;
ALTER TABLE hvac_devices ADD COLUMN account_generation INTEGER NOT NULL DEFAULT 0;
ALTER TABLE hvac_readings ADD COLUMN account_generation INTEGER NOT NULL DEFAULT 0;

CREATE INDEX hvac_readings_account_history
ON hvac_readings (device_id, account_generation, observed DESC);
