PRAGMA foreign_keys = ON;

CREATE TABLE IF NOT EXISTS laboratoryrequest
(
    EntryId INTEGER PRIMARY KEY AUTOINCREMENT,
    PatientId TEXT NOT NULL CHECK (length(PatientId) <= 50),
    PatientName TEXT NOT NULL CHECK (length(PatientName) <= 200),
    PatientAddress TEXT NOT NULL CHECK (length(PatientAddress) <= 500),
    DateOfBirth TEXT NOT NULL,
    Sex TEXT NOT NULL CHECK (Sex IN ('Male', 'Female')),
    PregnancyStatus TEXT NOT NULL DEFAULT '' CHECK (PregnancyStatus IN ('', 'Pregnant', 'Not pregnant', 'Unknown') AND (PregnancyStatus = '' OR Sex = 'Female')),
    CivilStatus TEXT NOT NULL CHECK (CivilStatus IN ('Single', 'Married', 'Widowed', 'Separated', 'Divorced')),
    PhysicianId TEXT NOT NULL CHECK (length(PhysicianId) <= 50),
    DateTimeReceived TEXT NOT NULL,
    DateTimeReleased TEXT,
    Specimen TEXT NOT NULL,
    CreatedByUserId INTEGER NOT NULL,
    CreatedAt TEXT NOT NULL DEFAULT (strftime('%Y-%m-%d %H:%M:%f', 'now')),
    FirstName TEXT CHECK (length(FirstName) <= 50),
    MiddleName TEXT NOT NULL DEFAULT '' CHECK (length(MiddleName) <= 50),
    LastName TEXT CHECK (length(LastName) <= 50),
    Suffix TEXT NOT NULL DEFAULT '' CHECK (length(Suffix) <= 20),
    LaboratoryCode TEXT CHECK (length(LaboratoryCode) <= 10),
    SerialNumber INTEGER,
    SubmissionId TEXT CHECK (length(SubmissionId) = 36),
    PayloadHash TEXT CHECK (length(PayloadHash) = 64),
    CONSTRAINT CK_LaboratoryRequest_Timestamps CHECK (DateTimeReleased >= DateTimeReceived),
    CONSTRAINT CK_LaboratoryRequest_Number CHECK
    (
        (LaboratoryCode IS NULL AND SerialNumber IS NULL) OR
        (LaboratoryCode IS NOT NULL AND SerialNumber IS NOT NULL AND
         LaboratoryCode IN ('LABCLCH', 'LABIMSER', 'LABMAHP', 'LABCODP', 'LABHEMA', 'LABASSS', 'LABSTOE', 'LABURIA', 'LABGRAM', 'LABHGB') AND
         SerialNumber > 0 AND CreatedByUserId > 0 AND FirstName IS NOT NULL AND LastName IS NOT NULL)
    )
);

CREATE UNIQUE INDEX IF NOT EXISTS UX_LaboratoryRequest_PatientId ON laboratoryrequest (PatientId);
CREATE UNIQUE INDEX IF NOT EXISTS UX_LaboratoryRequest_Serial ON laboratoryrequest (LaboratoryCode, CreatedByUserId, SerialNumber)
    WHERE LaboratoryCode IS NOT NULL;
CREATE UNIQUE INDEX IF NOT EXISTS UX_LaboratoryRequest_Submission ON laboratoryrequest (SubmissionId)
    WHERE SubmissionId IS NOT NULL;

CREATE TABLE IF NOT EXISTS LaboratoryRequestSerial
(
    LaboratoryCode TEXT NOT NULL,
    CreatedByUserId INTEGER NOT NULL,
    LastSerial INTEGER NOT NULL,
    PRIMARY KEY (LaboratoryCode, CreatedByUserId),
    CONSTRAINT CK_LaboratoryRequestSerial_Value CHECK (LastSerial > 0 AND CreatedByUserId > 0),
    CONSTRAINT CK_LaboratoryRequestSerial_Code CHECK (LaboratoryCode IN
        ('LABCLCH', 'LABIMSER', 'LABMAHP', 'LABCODP', 'LABHEMA', 'LABASSS', 'LABSTOE', 'LABURIA', 'LABGRAM', 'LABHGB'))
);

CREATE TABLE IF NOT EXISTS LaboratoryRequestResult
(
    EntryId INTEGER NOT NULL REFERENCES laboratoryrequest (EntryId) ON DELETE CASCADE,
    RowNumber INTEGER NOT NULL CHECK (RowNumber > 0),
    Section TEXT NOT NULL CHECK (length(Section) <= 100),
    Test TEXT NOT NULL CHECK (length(Test) <= 200 AND length(trim(Test)) > 0),
    Result TEXT NOT NULL CHECK (length(Result) <= 200),
    Unit TEXT NOT NULL CHECK (length(Unit) <= 50),
    ReferenceRange TEXT NOT NULL CHECK (length(ReferenceRange) <= 1000),
    LowerLimit TEXT NOT NULL CHECK (length(LowerLimit) <= 64),
    UpperLimit TEXT NOT NULL CHECK (length(UpperLimit) <= 64),
    Description TEXT NOT NULL CHECK (length(Description) <= 500),
    AfbField TEXT NOT NULL CHECK (length(AfbField) <= 200),
    PRIMARY KEY (EntryId, RowNumber)
);

CREATE TABLE IF NOT EXISTS LaboratoryRequestSignatory
(
    EntryId INTEGER NOT NULL REFERENCES laboratoryrequest (EntryId) ON DELETE CASCADE,
    Role TEXT NOT NULL CHECK (Role IN ('Pathologist', 'Examiner', 'Verifier')),
    Name TEXT NOT NULL CHECK (length(Name) <= 150 AND length(trim(Name)) > 0),
    Signature BLOB CHECK (Signature IS NULL OR length(Signature) <= 204800),
    UpdatedByUserId INTEGER NOT NULL,
    UpdatedAt TEXT NOT NULL DEFAULT (strftime('%Y-%m-%d %H:%M:%f', 'now')),
    UserId INTEGER,
    PRIMARY KEY (EntryId, Role)
);
CREATE INDEX IF NOT EXISTS IX_LaboratoryRequestSignatory_Name ON LaboratoryRequestSignatory (Role, Name, UpdatedAt DESC);
