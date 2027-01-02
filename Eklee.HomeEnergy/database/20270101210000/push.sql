CREATE TABLE thermostat_settings (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    revision INTEGER NOT NULL DEFAULT 0,
    account TEXT,
    enabled INTEGER NOT NULL DEFAULT 0 CHECK (enabled IN (0, 1)),
    latitude REAL,
    longitude REAL
);
INSERT INTO thermostat_settings (id) VALUES (1);

CREATE TABLE hvac_devices (
    id INTEGER PRIMARY KEY,
    name TEXT NOT NULL
);

CREATE TABLE hvac_readings (
    device_id INTEGER NOT NULL REFERENCES hvac_devices (id),
    observed INTEGER NOT NULL,
    temperature REAL NOT NULL,
    unit TEXT NOT NULL CHECK (unit IN ('C', 'F')),
    humidity REAL,
    mode INTEGER,
    activity INTEGER,
    outdoor_celsius REAL,
    runtime_start INTEGER,
    runtime_activity INTEGER,
    PRIMARY KEY (device_id, observed)
);
