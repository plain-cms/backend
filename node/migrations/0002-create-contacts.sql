-- Contact-form submissions (the plain contact-form plugin posts name/email/message).
CREATE TABLE contacts (
  id         INTEGER PRIMARY KEY AUTOINCREMENT,
  name       TEXT,
  email      TEXT NOT NULL,
  message    TEXT NOT NULL,
  created_at TEXT NOT NULL    -- ISO-8601 UTC, server-stamped
);

CREATE INDEX ix_contacts_created_at ON contacts (created_at);
