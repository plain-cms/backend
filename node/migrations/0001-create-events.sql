-- Analytics events for the plain sales-analytics plugin.
-- One row per view/click beacon; aggregated on read by GET /reports.
CREATE TABLE events (
  id         INTEGER PRIMARY KEY AUTOINCREMENT,
  type       TEXT NOT NULL,   -- 'view' | 'click'
  page       TEXT NOT NULL,   -- location.pathname
  cta        TEXT,            -- data-cta value (clicks only)
  referrer   TEXT,            -- document.referrer (views only)
  created_at TEXT NOT NULL    -- ISO-8601 UTC, server-stamped
);

CREATE INDEX ix_events_created_at ON events (created_at);
CREATE INDEX ix_events_page_type_created_at ON events (page, type, created_at);
