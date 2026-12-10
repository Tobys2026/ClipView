-- Migration 005: Add index for filename sorting and composite index for folder filtering + filename sorting

CREATE INDEX IF NOT EXISTS idx_videos_filename ON Videos(filename);
CREATE INDEX IF NOT EXISTS idx_videos_source_folder_filename ON Videos(source_folder_id, filename);
