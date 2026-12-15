-- The initializer disables foreign keys and restores indexes, triggers and the AUTOINCREMENT sequence.
CREATE TABLE laboratoryrequest_v3
(
    EntryId INTEGER PRIMARY KEY AUTOINCREMENT,
    PatientId TEXT NOT NULL CHECK (length(PatientId) <= 50),
    PatientName TEXT NOT NULL CHECK (length(PatientName) <= 200),
    PatientAddress TEXT NOT NULL CHECK (length(PatientAddress) <= 500),
    DateOfBirth TEXT NOT NULL,
    Sex TEXT NOT NULL CHECK (Sex IN ('Male', 'Female')),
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

INSERT INTO laboratoryrequest_v3
    (EntryId, PatientId, PatientName, PatientAddress, DateOfBirth, Sex, CivilStatus, PhysicianId,
     DateTimeReceived, DateTimeReleased, Specimen, CreatedByUserId, CreatedAt, FirstName, MiddleName,
     LastName, Suffix, LaboratoryCode, SerialNumber, SubmissionId, PayloadHash)
SELECT EntryId, PatientId, PatientName, PatientAddress, DateOfBirth, Sex, CivilStatus, PhysicianId,
       DateTimeReceived, DateTimeReleased, Specimen, CreatedByUserId, CreatedAt, FirstName, MiddleName,
       LastName, Suffix, LaboratoryCode, SerialNumber, SubmissionId, PayloadHash
FROM laboratoryrequest;

CREATE TABLE LaboratoryRequestSerial_v3
(
    LaboratoryCode TEXT NOT NULL,
    CreatedByUserId INTEGER NOT NULL,
    LastSerial INTEGER NOT NULL,
    PRIMARY KEY (LaboratoryCode, CreatedByUserId),
    CONSTRAINT CK_LaboratoryRequestSerial_Value CHECK (LastSerial > 0 AND CreatedByUserId > 0),
    CONSTRAINT CK_LaboratoryRequestSerial_Code CHECK (LaboratoryCode IN
        ('LABCLCH', 'LABIMSER', 'LABMAHP', 'LABCODP', 'LABHEMA', 'LABASSS', 'LABSTOE', 'LABURIA', 'LABGRAM', 'LABHGB'))
);

INSERT INTO LaboratoryRequestSerial_v3 (LaboratoryCode, CreatedByUserId, LastSerial)
SELECT LaboratoryCode, CreatedByUserId, LastSerial FROM LaboratoryRequestSerial;

-- Do not rename the old parent: its children's foreign-key targets must remain unchanged.
DROP TABLE laboratoryrequest;
DROP TABLE LaboratoryRequestSerial;
ALTER TABLE laboratoryrequest_v3 RENAME TO laboratoryrequest;
ALTER TABLE LaboratoryRequestSerial_v3 RENAME TO LaboratoryRequestSerial;
