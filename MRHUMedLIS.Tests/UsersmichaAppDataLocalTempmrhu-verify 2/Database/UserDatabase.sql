PRAGMA foreign_keys = ON;

CREATE TABLE IF NOT EXISTS Roles
(
    RoleId INTEGER PRIMARY KEY AUTOINCREMENT,
    RoleName TEXT NOT NULL UNIQUE CHECK (length(RoleName) <= 100)
);

INSERT INTO Roles (RoleName) VALUES
    ('Medical Laboratory Scientist(MLS)/Medical Technologist(MT)'),
    ('Laboratory Administrator'),
    ('Superuser')
ON CONFLICT (RoleName) DO NOTHING;

CREATE TABLE IF NOT EXISTS Users
(
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    Username TEXT NOT NULL UNIQUE CHECK (length(Username) <= 50),
    FirstName TEXT NOT NULL CHECK (length(FirstName) <= 50),
    MiddleName TEXT CHECK (length(MiddleName) <= 50),
    LastName TEXT NOT NULL CHECK (length(LastName) <= 50),
    EmailAddress TEXT NOT NULL UNIQUE CHECK (length(EmailAddress) <= 256),
    PasswordHash TEXT NOT NULL CHECK (length(PasswordHash) <= 100),
    RoleId INTEGER NOT NULL REFERENCES Roles (RoleId),
    AccountStatus TEXT NOT NULL DEFAULT 'Active' CHECK (AccountStatus IN ('Pending', 'Active', 'Inactive')),
    CreatedAt TEXT NOT NULL DEFAULT (strftime('%Y-%m-%d %H:%M:%f', 'now')),
    UpdatedAt TEXT,
    PrcLicenseNumber TEXT NOT NULL DEFAULT '' CHECK (length(PrcLicenseNumber) <= 50)
);

INSERT INTO Users (Username, FirstName, LastName, EmailAddress, PasswordHash, RoleId)
SELECT 'mrhu.superuser', 'MRHU', 'Superuser', 'mrhu.superuser@local.invalid',
    '$2a$12$IGR4bamPbo.fL5BQsrdmYuX9q0rPbO2v1x8MCBsZFyMBH79puolO.', RoleId
FROM Roles WHERE RoleName = 'Superuser'
ON CONFLICT (Username) DO NOTHING;

INSERT INTO Users (Username, FirstName, LastName, EmailAddress, PasswordHash, RoleId)
SELECT 'mrhu_db', 'MRHU', 'Database Administrator', 'mrhu_db@local.invalid',
    '$2a$12$0TiByqhLMQM22f.PqZrjP.rN/TZoxAVuHgLvn4dF0hpGav0DgW/M.', RoleId
FROM Roles WHERE RoleName = 'Laboratory Administrator'
ON CONFLICT (Username) DO NOTHING;

CREATE TABLE IF NOT EXISTS PasswordResetRequests
(
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    UserId INTEGER NOT NULL REFERENCES Users (Id) ON DELETE CASCADE,
    Status TEXT NOT NULL DEFAULT 'Pending' CHECK (Status IN
        ('Pending', 'Approved', 'Rejected', 'Consumed', 'Expired', 'Locked', 'Cancelled')),
    RequestedAt TEXT NOT NULL DEFAULT (strftime('%Y-%m-%d %H:%M:%f', 'now')),
    ApprovedByUserId INTEGER,
    ApprovedAt TEXT,
    ExpiresAt TEXT,
    CodeHash BLOB,
    FailedAttempts INTEGER NOT NULL DEFAULT 0 CHECK (FailedAttempts BETWEEN 0 AND 5),
    CompletedAt TEXT,
    CONSTRAINT CK_PasswordResetRequests_Code CHECK
        ((Status = 'Approved' AND CodeHash IS NOT NULL AND length(CodeHash) = 32 AND ExpiresAt IS NOT NULL)
         OR (Status <> 'Approved' AND CodeHash IS NULL))
);

CREATE UNIQUE INDEX IF NOT EXISTS UX_PasswordResetRequests_OpenUser ON PasswordResetRequests (UserId)
    WHERE Status IN ('Pending', 'Approved');
CREATE INDEX IF NOT EXISTS IX_PasswordResetRequests_RequestedAt ON PasswordResetRequests (RequestedAt DESC);

-- Audit snapshots intentionally survive deletion of their user or laboratory subject.
CREATE TABLE IF NOT EXISTS ActivityLog
(
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    ActorUserId INTEGER,
    ActorUsername TEXT NOT NULL CHECK (length(ActorUsername) <= 50),
    Action TEXT NOT NULL CHECK (length(Action) <= 100),
    TargetUserId INTEGER,
    EntryId INTEGER,
    Details TEXT NOT NULL DEFAULT '' CHECK (length(Details) <= 1000),
    CreatedAt TEXT NOT NULL DEFAULT (strftime('%Y-%m-%d %H:%M:%f', 'now'))
);
CREATE INDEX IF NOT EXISTS IX_ActivityLog_CreatedAt ON ActivityLog (CreatedAt DESC, Id DESC);

CREATE TABLE IF NOT EXISTS DeletedUserAttribution
(
    UserId INTEGER PRIMARY KEY,
    FullName TEXT NOT NULL,
    PrcLicenseNumber TEXT NOT NULL,
    RoleName TEXT NOT NULL DEFAULT ''
);

CREATE TABLE IF NOT EXISTS ApplicationSettings
(
    SettingKey TEXT PRIMARY KEY,
    SettingValue TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS AccountEntryDraft
(
    UserId INTEGER PRIMARY KEY REFERENCES Users (Id) ON DELETE CASCADE,
    Payload TEXT NOT NULL,
    UpdatedAt TEXT NOT NULL DEFAULT (strftime('%Y-%m-%d %H:%M:%f', 'now'))
);
