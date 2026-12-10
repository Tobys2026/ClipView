-- Migration 001: Initial Schema for ClipView (Spec §3)

CREATE TABLE IF NOT EXISTS SourceFolders (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    path TEXT NOT NULL UNIQUE,
    added_date TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS Videos (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    path TEXT NOT NULL UNIQUE,
    filename TEXT NOT NULL,
    size_bytes INTEGER NOT NULL,
    date_modified TEXT NOT NULL,
    date_created TEXT NOT NULL,
    duration_seconds REAL NULL,
    resolution_width INTEGER NULL,
    resolution_height INTEGER NULL,
    codec TEXT NULL,
    hash_partial TEXT NULL,
    hash_full TEXT NULL,
    status TEXT NOT NULL,
    source_folder_id INTEGER NOT NULL,
    FOREIGN KEY (source_folder_id) REFERENCES SourceFolders(id) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS Tags (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    name TEXT NOT NULL UNIQUE,
    color TEXT NOT NULL,
    is_preset INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE IF NOT EXISTS VideoTags (
    video_id INTEGER NOT NULL,
    tag_id INTEGER NOT NULL,
    PRIMARY KEY (video_id, tag_id),
    FOREIGN KEY (video_id) REFERENCES Videos(id) ON DELETE CASCADE,
    FOREIGN KEY (tag_id) REFERENCES Tags(id) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS ThumbnailCache (
    cache_key TEXT PRIMARY KEY,
    file_path TEXT NOT NULL,
    last_accessed TEXT NOT NULL,
    size_bytes INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS ScrubStrips (
    cache_key TEXT PRIMARY KEY,
    file_path TEXT NOT NULL,
    frame_count INTEGER NOT NULL,
    last_accessed TEXT NOT NULL,
    size_bytes INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS OperationLog (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    operation_type TEXT NOT NULL,
    timestamp TEXT NOT NULL,
    status TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS OperationLogEntries (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    operation_log_id INTEGER NOT NULL,
    video_id INTEGER NULL,
    source_path TEXT NOT NULL,
    dest_path TEXT NULL,
    FOREIGN KEY (operation_log_id) REFERENCES OperationLog(id) ON DELETE CASCADE,
    FOREIGN KEY (video_id) REFERENCES Videos(id) ON DELETE SET NULL
);

-- Indexes per spec §3 and Phase 3 requirement 4
CREATE UNIQUE INDEX IF NOT EXISTS idx_videos_path ON Videos(path);
CREATE INDEX IF NOT EXISTS idx_videos_source_folder_id ON Videos(source_folder_id);
CREATE INDEX IF NOT EXISTS idx_videos_status ON Videos(status);
CREATE INDEX IF NOT EXISTS idx_videos_size_bytes ON Videos(size_bytes);
CREATE INDEX IF NOT EXISTS idx_videos_duration_seconds ON Videos(duration_seconds);
CREATE INDEX IF NOT EXISTS idx_videos_resolution ON Videos(resolution_width, resolution_height);
CREATE INDEX IF NOT EXISTS idx_videos_date_modified ON Videos(date_modified);
