-- Analytics events for the plain sales-analytics plugin.
-- One row per view/click beacon; aggregated on read by GET /reports.
CREATE TABLE Events (
    Id        INTEGER PRIMARY KEY AUTOINCREMENT,
    Type      TEXT NOT NULL,   -- 'view' | 'click'
    Page      TEXT NOT NULL,   -- location.pathname
    Cta       TEXT,            -- data-cta value (clicks only)
    Referrer  TEXT,            -- document.referrer (views only)
    CreatedAt TEXT NOT NULL    -- ISO-8601 UTC, server-stamped
);

CREATE INDEX IX_Events_CreatedAt ON Events (CreatedAt);
CREATE INDEX IX_Events_Page_Type_CreatedAt ON Events (Page, Type, CreatedAt);
