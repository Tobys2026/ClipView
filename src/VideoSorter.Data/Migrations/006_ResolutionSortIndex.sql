-- Migration 006: Index the expression the resolution sort actually orders by.
--
-- GetPagedSorted orders by (resolution_width * resolution_height) for VideoSortField.Resolution.
-- idx_videos_resolution covers the two columns individually, which SQLite cannot use to satisfy an
-- ORDER BY over their product, so every page fetch under that sort built a temp b-tree over the
-- whole Videos table. An index on the expression itself makes the ordering a straight index scan.

CREATE INDEX IF NOT EXISTS idx_videos_resolution_pixels
    ON Videos((resolution_width * resolution_height));
