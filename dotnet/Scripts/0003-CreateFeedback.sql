-- Feedback messages (the plain feedback widget — a popup chat where visitors
-- send a short message). Collected by POST /feedback, read by GET /feedback.
CREATE TABLE Feedback (
    Id        INTEGER PRIMARY KEY AUTOINCREMENT,
    Message   TEXT NOT NULL,
    Email     TEXT,            -- optional
    Page      TEXT,            -- where they sent it from
    CreatedAt TEXT NOT NULL    -- ISO-8601 UTC, server-stamped
);

CREATE INDEX IX_Feedback_CreatedAt ON Feedback (CreatedAt);
