-- Feedback messages (the plain feedback widget — a popup chat where visitors
-- send a short message). Collected by POST /feedback, read by GET /feedback.
CREATE TABLE feedback (
  id         INTEGER PRIMARY KEY AUTOINCREMENT,
  message    TEXT NOT NULL,
  email      TEXT,            -- optional
  page       TEXT,            -- where they sent it from
  created_at TEXT NOT NULL    -- ISO-8601 UTC, server-stamped
);

CREATE INDEX ix_feedback_created_at ON feedback (created_at);
