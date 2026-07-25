-- Contact-form submissions (the plain contact-form plugin posts name/email/message).
CREATE TABLE Contacts (
    Id        INTEGER PRIMARY KEY AUTOINCREMENT,
    Name      TEXT,
    Email     TEXT NOT NULL,
    Message   TEXT NOT NULL,
    CreatedAt TEXT NOT NULL    -- ISO-8601 UTC, server-stamped
);

CREATE INDEX IX_Contacts_CreatedAt ON Contacts (CreatedAt);
