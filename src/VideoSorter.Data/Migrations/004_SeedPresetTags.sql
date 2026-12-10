-- Implements spec §4.7 & §3: Seed Explorer-style preset color tag labels
INSERT OR IGNORE INTO Tags (name, color, is_preset) VALUES
('Red', '#FF3B30', 1),
('Orange', '#FF9500', 1),
('Yellow', '#FFCC00', 1),
('Green', '#34C759', 1),
('Blue', '#007AFF', 1),
('Purple', '#AF52DE', 1),
('Gray', '#8E8E93', 1);
