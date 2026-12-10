-- Migration 002: Pinned Folders Schema for Phase 11 (Spec §4.2)

CREATE TABLE IF NOT EXISTS PinnedFolders (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    path TEXT NOT NULL UNIQUE,
    display_name TEXT NOT NULL,
    sort_order INTEGER NOT NULL DEFAULT 0,
    added_date TEXT NOT NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS idx_pinned_folders_path ON PinnedFolders(path);
CREATE INDEX IF NOT EXISTS idx_pinned_folders_sort_order ON PinnedFolders(sort_order);
