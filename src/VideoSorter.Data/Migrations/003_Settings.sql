-- Migration 003: Settings Table (Spec §4.4 & §4.11)

CREATE TABLE IF NOT EXISTS Settings (
    key TEXT PRIMARY KEY,
    value TEXT NOT NULL
);
