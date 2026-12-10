-- Migration 007: Index the case-insensitive path range scan used to delete a removed directory's rows.
--
-- DeleteByPathPrefix answers "remove every row beneath this folder". Expressed as
-- `path LIKE 'prefix%'` it could not use idx_videos_path, so it ran as a full table scan - and the
-- folder watcher calls it once per deleted path that is not a known video extension, so clearing a
-- folder of 1,000 sidecar files scanned the whole Videos table 1,000 times.
--
-- A half-open range (path >= prefix AND path < prefix + U+FFFF) is seekable, but only against an
-- index whose collation matches the comparison. Windows paths are case-insensitive and the previous
-- LIKE form was too, so the comparison has to stay NOCASE to avoid silently missing rows whose
-- recorded casing differs from the watcher event's. This index makes that form a range seek.

CREATE INDEX IF NOT EXISTS idx_videos_path_nocase ON Videos(path COLLATE NOCASE);
