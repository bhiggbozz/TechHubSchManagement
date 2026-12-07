using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Serilog;
using System.Reflection;
using System.Text.RegularExpressions;

namespace TechHub.Entity.Migration;

public class DatabaseInitializer : IHostedService
{
    private readonly IConfiguration _configuration;

    public DatabaseInitializer(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var connStr = _configuration.GetConnectionString("DbConnectionString");
        if (string.IsNullOrWhiteSpace(connStr))
        {
            Log.Warning("DatabaseInitializer: DbConnectionString not found. Skipping migration.");
            return;
        }

        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = "TechHub.Entity.Migration.Migration.Script_Initial.sql";

        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            Log.Error("DatabaseInitializer: Embedded resource '{Resource}' not found.", resourceName);
            return;
        }

        using var reader = new StreamReader(stream);
        var script = await reader.ReadToEndAsync();

        // Split by GO statements (SQL Server batch separator)
        var batches = script.Split(
            new[] { "\r\nGO\r\n", "\nGO\n", "\r\nGO\n", "\nGO\r\n", "\r\nGO", "\nGO", "GO\r\n", "GO\n" },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
        );

        Log.Information("DatabaseInitializer: Running initial migration ({BatchCount} batches)...", batches.Length);

        try
        {
            await using var connection = new SqlConnection(connStr);
            await connection.OpenAsync(cancellationToken);

            foreach (var batch in batches)
            {
                if (string.IsNullOrWhiteSpace(batch))
                    continue;

                await using var cmd = new SqlCommand(batch, connection);
                cmd.CommandTimeout = 120;
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            Log.Information("DatabaseInitializer: Initial migration completed successfully.");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "DatabaseInitializer: Initial migration script failed (non-fatal, continuing startup).");
        }

        // Schema migrations — run regardless of whether the main script succeeded
        try
        {
            var schemaMigrations = new[]
            {
                "IF OBJECT_ID('LessonContent', 'U') IS NOT NULL AND COL_LENGTH('LessonContent', 'IsActive') IS NULL ALTER TABLE LessonContent ADD IsActive BIT NOT NULL DEFAULT 1",
                "IF OBJECT_ID('LessonContent', 'U') IS NOT NULL AND COL_LENGTH('LessonContent', 'ShouldGenerateImage') IS NULL ALTER TABLE LessonContent ADD ShouldGenerateImage BIT NOT NULL DEFAULT 1",
                "IF OBJECT_ID('LessonContent', 'U') IS NOT NULL AND COL_LENGTH('LessonContent', 'ImageMaterialWords') IS NULL ALTER TABLE LessonContent ADD ImageMaterialWords NVARCHAR(2000) NULL",
                "IF OBJECT_ID('LessonContent', 'U') IS NOT NULL AND COL_LENGTH('LessonContent', 'ImageCount') IS NULL ALTER TABLE LessonContent ADD ImageCount INT NOT NULL DEFAULT 1",
                // Recorded (default, every lesson from before this existed) or Live
                "IF OBJECT_ID('LessonContent', 'U') IS NOT NULL AND COL_LENGTH('LessonContent', 'DeliveryMode') IS NULL ALTER TABLE LessonContent ADD DeliveryMode NVARCHAR(20) NOT NULL DEFAULT 'Recorded'",
                "IF OBJECT_ID('ClassPreparation', 'U') IS NOT NULL AND COL_LENGTH('ClassPreparation', 'AutoApprovalEligible') IS NULL ALTER TABLE ClassPreparation ADD AutoApprovalEligible BIT NOT NULL DEFAULT 0",
                "IF OBJECT_ID('ClassPreparation', 'U') IS NOT NULL AND COL_LENGTH('ClassPreparation', 'IsActive') IS NULL ALTER TABLE ClassPreparation ADD IsActive BIT DEFAULT 1",
                "ALTER TABLE AssessmentQuestion ADD SubTopicId UNIQUEIDENTIFIER NULL",
                "ALTER TABLE School ADD State NVARCHAR(100) NULL",
                "IF OBJECT_ID('SchoolFeature', 'U') IS NULL CREATE TABLE SchoolFeature (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), SchoolId UNIQUEIDENTIFIER NOT NULL, FeatureKey NVARCHAR(100) NOT NULL, IsEnabled BIT NOT NULL DEFAULT 0, ConfigurationJson NVARCHAR(MAX) NULL, CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), UpdatedAt DATETIME2 NULL, CreatedBy UNIQUEIDENTIFIER NULL, IsActive BIT NOT NULL DEFAULT 1, CONSTRAINT PK_SchoolFeature PRIMARY KEY (Id), CONSTRAINT UQ_SchoolFeature_School_Key UNIQUE (SchoolId, FeatureKey))",
                "IF OBJECT_ID('SchoolFeature', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_SchoolFeature_SchoolId' AND object_id = OBJECT_ID('SchoolFeature')) CREATE INDEX IX_SchoolFeature_SchoolId ON SchoolFeature(SchoolId)",
                "IF OBJECT_ID('LessonGenerationPrompt', 'U') IS NULL CREATE TABLE LessonGenerationPrompt (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), SchoolId UNIQUEIDENTIFIER NOT NULL, LessonId UNIQUEIDENTIFIER NOT NULL, CreatedBy UNIQUEIDENTIFIER NOT NULL, PromptText NVARCHAR(MAX) NOT NULL, TeacherPrompt NVARCHAR(MAX) NULL, AgentType NVARCHAR(100) NOT NULL, Style NVARCHAR(200) NULL, [Status] NVARCHAR(20) NOT NULL DEFAULT 'Pending', MediaId UNIQUEIDENTIFIER NULL, ImageUrl NVARCHAR(1000) NULL, ImagePublicId NVARCHAR(500) NULL, ErrorMessage NVARCHAR(2000) NULL, CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), IsActive BIT NOT NULL DEFAULT 1, CONSTRAINT PK_LessonGenerationPrompt PRIMARY KEY (Id))",
                "IF OBJECT_ID('LessonGenerationPrompt', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_LessonGenerationPrompt_LessonId_SchoolId' AND object_id = OBJECT_ID('LessonGenerationPrompt')) CREATE INDEX IX_LessonGenerationPrompt_LessonId_SchoolId ON LessonGenerationPrompt(LessonId, SchoolId, CreatedAt DESC)",
                "IF OBJECT_ID('PasswordResetToken', 'U') IS NULL CREATE TABLE PasswordResetToken (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), UserId UNIQUEIDENTIFIER NOT NULL, SchoolId UNIQUEIDENTIFIER NOT NULL, Token NVARCHAR(200) NOT NULL, ExpiresAt DATETIME2 NOT NULL, CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), IsUsed BIT NOT NULL DEFAULT 0, CONSTRAINT PK_PasswordResetToken PRIMARY KEY (Id))",
                "IF OBJECT_ID('PasswordResetToken', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_PasswordResetToken_Token' AND object_id = OBJECT_ID('PasswordResetToken')) CREATE UNIQUE INDEX UQ_PasswordResetToken_Token ON PasswordResetToken(Token)",
                "IF OBJECT_ID('PasswordResetToken', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PasswordResetToken_UserId' AND object_id = OBJECT_ID('PasswordResetToken')) CREATE INDEX IX_PasswordResetToken_UserId ON PasswordResetToken(UserId)",
                "IF OBJECT_ID('StudentParent', 'U') IS NULL CREATE TABLE StudentParent (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), StudentId UNIQUEIDENTIFIER NOT NULL, ParentId UNIQUEIDENTIFIER NOT NULL, SchoolId UNIQUEIDENTIFIER NOT NULL, CreatedBy UNIQUEIDENTIFIER NOT NULL, CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), IsActive BIT NOT NULL DEFAULT 1, CONSTRAINT PK_StudentParent PRIMARY KEY (Id))",
                "IF OBJECT_ID('StudentParent', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_StudentParent_Student_Parent_Active' AND object_id = OBJECT_ID('StudentParent')) CREATE UNIQUE INDEX UQ_StudentParent_Student_Parent_Active ON StudentParent(StudentId, ParentId) WHERE IsActive = 1",
                "IF OBJECT_ID('StudentParent', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_StudentParent_ParentId' AND object_id = OBJECT_ID('StudentParent')) CREATE INDEX IX_StudentParent_ParentId ON StudentParent(ParentId) WHERE IsActive = 1",
                "IF OBJECT_ID('StudentParent', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_StudentParent_StudentId' AND object_id = OBJECT_ID('StudentParent')) CREATE INDEX IX_StudentParent_StudentId ON StudentParent(StudentId) WHERE IsActive = 1",

                // School calendar: academic session -> terms (dates are SQL DATE, inclusive, no time/timezone component)
                "IF OBJECT_ID('AcademicSession', 'U') IS NULL CREATE TABLE AcademicSession (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), SchoolId UNIQUEIDENTIFIER NOT NULL, Name NVARCHAR(100) NOT NULL, StartDate DATE NOT NULL, EndDate DATE NOT NULL, CreatedBy UNIQUEIDENTIFIER NOT NULL, CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), ModifiedAt DATETIME2 NULL, IsActive BIT NOT NULL DEFAULT 1, CONSTRAINT PK_AcademicSession PRIMARY KEY (Id))",
                "IF OBJECT_ID('AcademicSession', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AcademicSession_School_Dates' AND object_id = OBJECT_ID('AcademicSession')) CREATE INDEX IX_AcademicSession_School_Dates ON AcademicSession(SchoolId, StartDate, EndDate) WHERE IsActive = 1",
                "IF OBJECT_ID('AcademicTerm', 'U') IS NULL CREATE TABLE AcademicTerm (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), SessionId UNIQUEIDENTIFIER NOT NULL, SchoolId UNIQUEIDENTIFIER NOT NULL, Name NVARCHAR(100) NOT NULL, Sequence INT NOT NULL DEFAULT 0, StartDate DATE NOT NULL, EndDate DATE NOT NULL, CreatedBy UNIQUEIDENTIFIER NOT NULL, CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), IsActive BIT NOT NULL DEFAULT 1, CONSTRAINT PK_AcademicTerm PRIMARY KEY (Id))",
                "IF OBJECT_ID('AcademicTerm', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AcademicTerm_SessionId' AND object_id = OBJECT_ID('AcademicTerm')) CREATE INDEX IX_AcademicTerm_SessionId ON AcademicTerm(SessionId, Sequence) WHERE IsActive = 1",

                // School calendar entries (assessment/quiz periods, exams, holidays) and the before/after log of edits made by someone other than the creator
                "IF OBJECT_ID('CalendarEntry', 'U') IS NULL CREATE TABLE CalendarEntry (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), SchoolId UNIQUEIDENTIFIER NOT NULL, SessionId UNIQUEIDENTIFIER NOT NULL, TermId UNIQUEIDENTIFIER NULL, Title NVARCHAR(100) NOT NULL, EntryType NVARCHAR(30) NOT NULL, Description NVARCHAR(500) NULL, StartDate DATE NOT NULL, EndDate DATE NOT NULL, ScopeType NVARCHAR(20) NOT NULL, ClassroomId UNIQUEIDENTIFIER NULL, SubjectId UNIQUEIDENTIFIER NULL, CreatedBy UNIQUEIDENTIFIER NOT NULL, CreatedByRole NVARCHAR(30) NOT NULL, CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), ModifiedAt DATETIME2 NULL, SupersededLevel INT NOT NULL DEFAULT 0, IsActive BIT NOT NULL DEFAULT 1, CONSTRAINT PK_CalendarEntry PRIMARY KEY (Id))",
                "IF OBJECT_ID('CalendarEntry', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_CalendarEntry_School_Dates' AND object_id = OBJECT_ID('CalendarEntry')) CREATE INDEX IX_CalendarEntry_School_Dates ON CalendarEntry(SchoolId, StartDate, EndDate) WHERE IsActive = 1",
                "IF OBJECT_ID('CalendarEntryChange', 'U') IS NULL CREATE TABLE CalendarEntryChange (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), EntryId UNIQUEIDENTIFIER NOT NULL, SchoolId UNIQUEIDENTIFIER NOT NULL, ChangedBy UNIQUEIDENTIFIER NOT NULL, ChangedByRole NVARCHAR(30) NOT NULL, ChangedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), Action NVARCHAR(20) NOT NULL, OldTitle NVARCHAR(100) NULL, NewTitle NVARCHAR(100) NULL, OldEntryType NVARCHAR(30) NULL, NewEntryType NVARCHAR(30) NULL, OldStartDate DATE NULL, OldEndDate DATE NULL, NewStartDate DATE NULL, NewEndDate DATE NULL, OnOthersEntry BIT NOT NULL DEFAULT 0, CONSTRAINT PK_CalendarEntryChange PRIMARY KEY (Id))",
                "IF OBJECT_ID('CalendarEntryChange', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_CalendarEntryChange_EntryId' AND object_id = OBJECT_ID('CalendarEntryChange')) CREATE INDEX IX_CalendarEntryChange_EntryId ON CalendarEntryChange(EntryId, ChangedAt)",

                // Academic session/term stamped on quizzes, assessments and their attempts when they are created, so term reports filter on a plain indexed column (no calendar join). Nullable: no calendar / term break / pre-calendar records stay null.
                "IF OBJECT_ID('Quiz', 'U') IS NOT NULL AND COL_LENGTH('Quiz', 'SessionId') IS NULL ALTER TABLE Quiz ADD SessionId UNIQUEIDENTIFIER NULL, TermId UNIQUEIDENTIFIER NULL",
                "IF OBJECT_ID('Quiz', 'U') IS NOT NULL AND COL_LENGTH('Quiz', 'TermId') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Quiz_School_Term' AND object_id = OBJECT_ID('Quiz')) CREATE INDEX IX_Quiz_School_Term ON Quiz(SchoolId, TermId)",
                "IF OBJECT_ID('QuizAttempt', 'U') IS NOT NULL AND COL_LENGTH('QuizAttempt', 'SessionId') IS NULL ALTER TABLE QuizAttempt ADD SessionId UNIQUEIDENTIFIER NULL, TermId UNIQUEIDENTIFIER NULL",
                "IF OBJECT_ID('QuizAttempt', 'U') IS NOT NULL AND COL_LENGTH('QuizAttempt', 'TermId') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_QuizAttempt_School_Term' AND object_id = OBJECT_ID('QuizAttempt')) CREATE INDEX IX_QuizAttempt_School_Term ON QuizAttempt(SchoolId, TermId) INCLUDE (Status)",
                "IF OBJECT_ID('Assessments', 'U') IS NOT NULL AND COL_LENGTH('Assessments', 'SessionId') IS NULL ALTER TABLE Assessments ADD SessionId UNIQUEIDENTIFIER NULL, TermId UNIQUEIDENTIFIER NULL",
                "IF OBJECT_ID('Assessments', 'U') IS NOT NULL AND COL_LENGTH('Assessments', 'TermId') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Assessments_School_Term' AND object_id = OBJECT_ID('Assessments')) CREATE INDEX IX_Assessments_School_Term ON Assessments(SchoolId, TermId)",
                "IF OBJECT_ID('AssessmentAttempt', 'U') IS NOT NULL AND COL_LENGTH('AssessmentAttempt', 'SessionId') IS NULL ALTER TABLE AssessmentAttempt ADD SessionId UNIQUEIDENTIFIER NULL, TermId UNIQUEIDENTIFIER NULL",
                "IF OBJECT_ID('AssessmentAttempt', 'U') IS NOT NULL AND COL_LENGTH('AssessmentAttempt', 'TermId') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AssessmentAttempt_School_Term' AND object_id = OBJECT_ID('AssessmentAttempt')) CREATE INDEX IX_AssessmentAttempt_School_Term ON AssessmentAttempt(SchoolId, TermId) INCLUDE (Status)",
                // Report cards: school settings, grade bands, behaviour list; per-subject score items; computed scores/results; the card itself; its behaviour ratings; and the queued-build job log.
                "IF OBJECT_ID('ReportCardSettings', 'U') IS NULL CREATE TABLE ReportCardSettings (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), SchoolId UNIQUEIDENTIFIER NOT NULL, CaMaxMarks INT NOT NULL DEFAULT 40, ExamMaxMarks INT NOT NULL DEFAULT 60, RatingMax INT NOT NULL DEFAULT 5, AnnualSummary BIT NOT NULL DEFAULT 0, TemplateKey NVARCHAR(50) NULL, TemplateOptions NVARCHAR(MAX) NULL, UpdatedBy UNIQUEIDENTIFIER NULL, UpdatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), CONSTRAINT PK_ReportCardSettings PRIMARY KEY (Id))",
                "IF OBJECT_ID('ReportCardSettings', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_ReportCardSettings_School' AND object_id = OBJECT_ID('ReportCardSettings')) CREATE UNIQUE INDEX UQ_ReportCardSettings_School ON ReportCardSettings(SchoolId)",
                // Boilerplate note (resumption date, fees notice, etc.) shown on every card that term, set once per school by an admin.
                "IF OBJECT_ID('ReportCardSettings', 'U') IS NOT NULL AND COL_LENGTH('ReportCardSettings', 'DefaultAdditionalInfo') IS NULL ALTER TABLE ReportCardSettings ADD DefaultAdditionalInfo NVARCHAR(1000) NULL",
                "IF OBJECT_ID('ReportGradeBand', 'U') IS NULL CREATE TABLE ReportGradeBand (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), SchoolId UNIQUEIDENTIFIER NOT NULL, Grade NVARCHAR(10) NOT NULL, MinScore DECIMAL(5,2) NOT NULL, MaxScore DECIMAL(5,2) NOT NULL, Meaning NVARCHAR(100) NULL, SortOrder INT NOT NULL DEFAULT 0, CONSTRAINT PK_ReportGradeBand PRIMARY KEY (Id))",
                "IF OBJECT_ID('ReportGradeBand', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ReportGradeBand_School' AND object_id = OBJECT_ID('ReportGradeBand')) CREATE INDEX IX_ReportGradeBand_School ON ReportGradeBand(SchoolId, SortOrder)",
                "IF OBJECT_ID('ReportBehaviourItem', 'U') IS NULL CREATE TABLE ReportBehaviourItem (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), SchoolId UNIQUEIDENTIFIER NOT NULL, Name NVARCHAR(100) NOT NULL, SortOrder INT NOT NULL DEFAULT 0, IsActive BIT NOT NULL DEFAULT 1, CONSTRAINT PK_ReportBehaviourItem PRIMARY KEY (Id))",
                "IF OBJECT_ID('ReportBehaviourItem', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ReportBehaviourItem_School' AND object_id = OBJECT_ID('ReportBehaviourItem')) CREATE INDEX IX_ReportBehaviourItem_School ON ReportBehaviourItem(SchoolId, SortOrder)",
                "IF OBJECT_ID('ReportScoreItem', 'U') IS NULL CREATE TABLE ReportScoreItem (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), SchoolId UNIQUEIDENTIFIER NOT NULL, ClassroomId UNIQUEIDENTIFIER NOT NULL, SubjectId UNIQUEIDENTIFIER NOT NULL, TermId UNIQUEIDENTIFIER NOT NULL, ItemType NVARCHAR(20) NOT NULL, SourceId NVARCHAR(50) NULL, Name NVARCHAR(200) NOT NULL, FixedWeight DECIMAL(5,2) NULL, IsExam BIT NOT NULL DEFAULT 0, AttemptRule NVARCHAR(10) NOT NULL DEFAULT 'First', DisplayOrder INT NOT NULL DEFAULT 0, CreatedBy UNIQUEIDENTIFIER NOT NULL, CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), IsActive BIT NOT NULL DEFAULT 1, CONSTRAINT PK_ReportScoreItem PRIMARY KEY (Id))",
                "IF OBJECT_ID('ReportScoreItem', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ReportScoreItem_Subject' AND object_id = OBJECT_ID('ReportScoreItem')) CREATE INDEX IX_ReportScoreItem_Subject ON ReportScoreItem(ClassroomId, SubjectId, TermId) WHERE IsActive = 1",
                "IF OBJECT_ID('ReportSubjectConfig', 'U') IS NULL CREATE TABLE ReportSubjectConfig (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), SchoolId UNIQUEIDENTIFIER NOT NULL, ClassroomId UNIQUEIDENTIFIER NOT NULL, SubjectId UNIQUEIDENTIFIER NOT NULL, TermId UNIQUEIDENTIFIER NOT NULL, MissedRule NVARCHAR(10) NOT NULL DEFAULT 'Skip', UpdatedBy UNIQUEIDENTIFIER NULL, UpdatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), CONSTRAINT PK_ReportSubjectConfig PRIMARY KEY (Id))",
                "IF OBJECT_ID('ReportSubjectConfig', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_ReportSubjectConfig' AND object_id = OBJECT_ID('ReportSubjectConfig')) CREATE UNIQUE INDEX UQ_ReportSubjectConfig ON ReportSubjectConfig(ClassroomId, SubjectId, TermId)",
                "IF OBJECT_ID('ReportScoreEntry', 'U') IS NULL CREATE TABLE ReportScoreEntry (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), SchoolId UNIQUEIDENTIFIER NOT NULL, ItemId UNIQUEIDENTIFIER NOT NULL, StudentId UNIQUEIDENTIFIER NOT NULL, ScorePercent DECIMAL(6,2) NULL, AutoPercent DECIMAL(6,2) NULL, Source NVARCHAR(10) NOT NULL DEFAULT 'Auto', Taken BIT NOT NULL DEFAULT 0, PendingGrading BIT NOT NULL DEFAULT 0, UpdatedBy UNIQUEIDENTIFIER NULL, UpdatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), CONSTRAINT PK_ReportScoreEntry PRIMARY KEY (Id))",
                "IF OBJECT_ID('ReportScoreEntry', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_ReportScoreEntry' AND object_id = OBJECT_ID('ReportScoreEntry')) CREATE UNIQUE INDEX UQ_ReportScoreEntry ON ReportScoreEntry(ItemId, StudentId)",
                "IF OBJECT_ID('ReportSubjectResult', 'U') IS NULL CREATE TABLE ReportSubjectResult (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), SchoolId UNIQUEIDENTIFIER NOT NULL, ClassroomId UNIQUEIDENTIFIER NOT NULL, SubjectId UNIQUEIDENTIFIER NOT NULL, TermId UNIQUEIDENTIFIER NOT NULL, StudentId UNIQUEIDENTIFIER NOT NULL, CaPercent DECIMAL(6,2) NULL, ExamPercent DECIMAL(6,2) NULL, CaMarks DECIMAL(6,2) NULL, ExamMarks DECIMAL(6,2) NULL, TotalMarks DECIMAL(6,2) NULL, Grade NVARCHAR(10) NULL, ExamMissed BIT NOT NULL DEFAULT 0, HasPending BIT NOT NULL DEFAULT 0, GeneratedBy UNIQUEIDENTIFIER NULL, GeneratedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), CONSTRAINT PK_ReportSubjectResult PRIMARY KEY (Id))",
                "IF OBJECT_ID('ReportSubjectResult', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_ReportSubjectResult' AND object_id = OBJECT_ID('ReportSubjectResult')) CREATE UNIQUE INDEX UQ_ReportSubjectResult ON ReportSubjectResult(ClassroomId, SubjectId, TermId, StudentId)",
                "IF OBJECT_ID('ReportSubjectResult', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ReportSubjectResult_Student' AND object_id = OBJECT_ID('ReportSubjectResult')) CREATE INDEX IX_ReportSubjectResult_Student ON ReportSubjectResult(StudentId, TermId)",
                "IF OBJECT_ID('ReportCard', 'U') IS NULL CREATE TABLE ReportCard (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), SchoolId UNIQUEIDENTIFIER NOT NULL, ClassroomId UNIQUEIDENTIFIER NOT NULL, StudentId UNIQUEIDENTIFIER NOT NULL, SessionId UNIQUEIDENTIFIER NULL, TermId UNIQUEIDENTIFIER NOT NULL, Status NVARCHAR(20) NOT NULL DEFAULT 'Draft', ShowPosition BIT NOT NULL DEFAULT 0, ClassPosition INT NULL, ClassSize INT NULL, AverageScore DECIMAL(6,2) NULL, AttendancePresent INT NULL, AttendanceTotal INT NULL, ClassTeacherRemark NVARCHAR(1000) NULL, ClassTeacherId UNIQUEIDENTIFIER NULL, HeadTeacherRemark NVARCHAR(1000) NULL, ApprovedBy UNIQUEIDENTIFIER NULL, ApprovedAt DATETIME2 NULL, SnapshotJson NVARCHAR(MAX) NULL, CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), UpdatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), CONSTRAINT PK_ReportCard PRIMARY KEY (Id))",
                "IF OBJECT_ID('ReportCard', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_ReportCard_Student_Term' AND object_id = OBJECT_ID('ReportCard')) CREATE UNIQUE INDEX UQ_ReportCard_Student_Term ON ReportCard(StudentId, TermId)",
                "IF OBJECT_ID('ReportCard', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ReportCard_Class_Term' AND object_id = OBJECT_ID('ReportCard')) CREATE INDEX IX_ReportCard_Class_Term ON ReportCard(ClassroomId, TermId)",
                "IF OBJECT_ID('ReportCardBehaviour', 'U') IS NULL CREATE TABLE ReportCardBehaviour (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), CardId UNIQUEIDENTIFIER NOT NULL, ItemName NVARCHAR(100) NOT NULL, Rating INT NULL, Comment NVARCHAR(300) NULL, CONSTRAINT PK_ReportCardBehaviour PRIMARY KEY (Id))",
                "IF OBJECT_ID('ReportCardBehaviour', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_ReportCardBehaviour' AND object_id = OBJECT_ID('ReportCardBehaviour')) CREATE UNIQUE INDEX UQ_ReportCardBehaviour ON ReportCardBehaviour(CardId, ItemName)",
                "IF OBJECT_ID('ReportJob', 'U') IS NULL CREATE TABLE ReportJob (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), SchoolId UNIQUEIDENTIFIER NOT NULL, ClassroomId UNIQUEIDENTIFIER NOT NULL, TermId UNIQUEIDENTIFIER NOT NULL, JobType NVARCHAR(30) NOT NULL, Status NVARCHAR(20) NOT NULL DEFAULT 'Queued', Total INT NOT NULL DEFAULT 0, Done INT NOT NULL DEFAULT 0, Error NVARCHAR(2000) NULL, CreatedBy UNIQUEIDENTIFIER NOT NULL, CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), StartedAt DATETIME2 NULL, FinishedAt DATETIME2 NULL, CONSTRAINT PK_ReportJob PRIMARY KEY (Id))",
                "IF OBJECT_ID('ReportJob', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ReportJob_Class_Term' AND object_id = OBJECT_ID('ReportJob')) CREATE INDEX IX_ReportJob_Class_Term ON ReportJob(ClassroomId, TermId, Status)",
                "IF OBJECT_ID('ReportCard', 'U') IS NOT NULL AND COL_LENGTH('ReportCard', 'ReviewNote') IS NULL ALTER TABLE ReportCard ADD ReviewNote NVARCHAR(500) NULL, SubmittedAt DATETIME2 NULL, SubmittedBy UNIQUEIDENTIFIER NULL, PublishedAt DATETIME2 NULL, PublishedBy UNIQUEIDENTIFIER NULL",
                // Random token minted on every (re-)approval, encoded into the printed card's QR code so a scan can be verified publicly without exposing scores.
                "IF OBJECT_ID('ReportCard', 'U') IS NOT NULL AND COL_LENGTH('ReportCard', 'VerificationToken') IS NULL ALTER TABLE ReportCard ADD VerificationToken NVARCHAR(64) NULL",
                // Continuous-assessment (CA) report cards: a lighter, scores-only interim card, separate from the term card, same Draft->Published workflow.
                "IF OBJECT_ID('ReportCardSettings', 'U') IS NOT NULL AND COL_LENGTH('ReportCardSettings', 'CaEnabled') IS NULL ALTER TABLE ReportCardSettings ADD CaEnabled BIT NOT NULL DEFAULT 0, CaTemplateKey NVARCHAR(50) NULL, CaTemplateOptions NVARCHAR(MAX) NULL",
                "IF OBJECT_ID('ReportCard', 'U') IS NOT NULL AND COL_LENGTH('ReportCard', 'CardType') IS NULL ALTER TABLE ReportCard ADD CardType NVARCHAR(10) NOT NULL DEFAULT 'Term'",
                // One card per student+term+type now (was one per student+term): a student can have both a Term and a CA card for the same term.
                "IF OBJECT_ID('ReportCard', 'U') IS NOT NULL AND EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_ReportCard_Student_Term' AND object_id = OBJECT_ID('ReportCard')) DROP INDEX UQ_ReportCard_Student_Term ON ReportCard",
                "IF OBJECT_ID('ReportCard', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_ReportCard_Student_Term_Type' AND object_id = OBJECT_ID('ReportCard')) CREATE UNIQUE INDEX UQ_ReportCard_Student_Term_Type ON ReportCard(StudentId, TermId, CardType)",
                "IF OBJECT_ID('ReportJob', 'U') IS NOT NULL AND COL_LENGTH('ReportJob', 'CardType') IS NULL ALTER TABLE ReportJob ADD CardType NVARCHAR(10) NOT NULL DEFAULT 'Term'",

                // Parent-set practice quizzes: separate from teacher Assessments/Quiz so they never reach school rankings or performance snapshots.
                "IF OBJECT_ID('ParentQuizConfig', 'U') IS NULL CREATE TABLE ParentQuizConfig (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), SchoolId UNIQUEIDENTIFIER NOT NULL, ParentId UNIQUEIDENTIFIER NOT NULL, QuestionCount INT NOT NULL DEFAULT 10, Mode NVARCHAR(20) NOT NULL DEFAULT 'Mix', TimeLimitMinutes INT NULL, PassMarkPercent INT NOT NULL DEFAULT 50, ShuffleQuestions BIT NOT NULL DEFAULT 1, CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), UpdatedAt DATETIME2 NULL, CONSTRAINT PK_ParentQuizConfig PRIMARY KEY (Id))",
                "IF OBJECT_ID('ParentQuizConfig', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_ParentQuizConfig_Parent' AND object_id = OBJECT_ID('ParentQuizConfig')) CREATE UNIQUE INDEX UQ_ParentQuizConfig_Parent ON ParentQuizConfig(ParentId, SchoolId)",
                "IF OBJECT_ID('ParentQuiz', 'U') IS NULL CREATE TABLE ParentQuiz (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), SchoolId UNIQUEIDENTIFIER NOT NULL, ParentId UNIQUEIDENTIFIER NOT NULL, StudentId UNIQUEIDENTIFIER NOT NULL, SubjectId UNIQUEIDENTIFIER NOT NULL, SubjectName NVARCHAR(200) NOT NULL, TopicNames NVARCHAR(1000) NULL, Title NVARCHAR(200) NOT NULL, Mode NVARCHAR(20) NOT NULL DEFAULT 'Mix', QuestionCount INT NOT NULL, TimeLimitMinutes INT NULL, PassMarkPercent INT NOT NULL DEFAULT 50, Status NVARCHAR(20) NOT NULL DEFAULT 'Pending', SessionId UNIQUEIDENTIFIER NULL, TermId UNIQUEIDENTIFIER NULL, CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), CompletedAt DATETIME2 NULL, IsActive BIT NOT NULL DEFAULT 1, CONSTRAINT PK_ParentQuiz PRIMARY KEY (Id))",
                "IF OBJECT_ID('ParentQuiz', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ParentQuiz_Parent' AND object_id = OBJECT_ID('ParentQuiz')) CREATE INDEX IX_ParentQuiz_Parent ON ParentQuiz(ParentId, StudentId, CreatedAt DESC)",
                "IF OBJECT_ID('ParentQuiz', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ParentQuiz_Student' AND object_id = OBJECT_ID('ParentQuiz')) CREATE INDEX IX_ParentQuiz_Student ON ParentQuiz(StudentId, Status) INCLUDE (ParentId, CreatedAt)",
                "IF OBJECT_ID('ParentQuizQuestion', 'U') IS NULL CREATE TABLE ParentQuizQuestion (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), QuizId UNIQUEIDENTIFIER NOT NULL, QuestionId UNIQUEIDENTIFIER NOT NULL, DisplayOrder INT NOT NULL DEFAULT 0, DifficultyLevel INT NOT NULL DEFAULT 0, CONSTRAINT PK_ParentQuizQuestion PRIMARY KEY (Id))",
                "IF OBJECT_ID('ParentQuizQuestion', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ParentQuizQuestion_Quiz' AND object_id = OBJECT_ID('ParentQuizQuestion')) CREATE INDEX IX_ParentQuizQuestion_Quiz ON ParentQuizQuestion(QuizId, DisplayOrder)",
                "IF OBJECT_ID('ParentQuizQuestion', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ParentQuizQuestion_Question' AND object_id = OBJECT_ID('ParentQuizQuestion')) CREATE INDEX IX_ParentQuizQuestion_Question ON ParentQuizQuestion(QuestionId)",
                "IF OBJECT_ID('ParentQuizAttempt', 'U') IS NULL CREATE TABLE ParentQuizAttempt (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), QuizId UNIQUEIDENTIFIER NOT NULL, StudentId UNIQUEIDENTIFIER NOT NULL, SchoolId UNIQUEIDENTIFIER NOT NULL, Status NVARCHAR(20) NOT NULL DEFAULT 'InProgress', StartedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), SubmittedAt DATETIME2 NULL, TimeTakenSeconds INT NULL, TotalQuestions INT NOT NULL DEFAULT 0, TotalCorrect INT NOT NULL DEFAULT 0, TotalWrong INT NOT NULL DEFAULT 0, TotalSkipped INT NOT NULL DEFAULT 0, ScorePercent DECIMAL(5,2) NULL, IsPassed BIT NULL, CONSTRAINT PK_ParentQuizAttempt PRIMARY KEY (Id))",
                "IF OBJECT_ID('ParentQuizAttempt', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_ParentQuizAttempt_Quiz' AND object_id = OBJECT_ID('ParentQuizAttempt')) CREATE UNIQUE INDEX UQ_ParentQuizAttempt_Quiz ON ParentQuizAttempt(QuizId)",
                "IF OBJECT_ID('ParentQuizAnswer', 'U') IS NULL CREATE TABLE ParentQuizAnswer (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), AttemptId UNIQUEIDENTIFIER NOT NULL, QuestionId UNIQUEIDENTIFIER NOT NULL, SelectedOptionId UNIQUEIDENTIFIER NULL, IsCorrect BIT NOT NULL DEFAULT 0, IsSkipped BIT NOT NULL DEFAULT 0, CONSTRAINT PK_ParentQuizAnswer PRIMARY KEY (Id))",
                "IF OBJECT_ID('ParentQuizAnswer', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ParentQuizAnswer_Attempt' AND object_id = OBJECT_ID('ParentQuizAnswer')) CREATE INDEX IX_ParentQuizAnswer_Attempt ON ParentQuizAnswer(AttemptId)",

                // Live classes: a teacher plus up to three picked students (audio via LiveKit, board via SignalR).
                "IF OBJECT_ID('LiveClass', 'U') IS NULL CREATE TABLE LiveClass (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), SchoolId UNIQUEIDENTIFIER NOT NULL, LessonId UNIQUEIDENTIFIER NOT NULL, ClassroomId UNIQUEIDENTIFIER NOT NULL, SubjectId UNIQUEIDENTIFIER NULL, TeacherId UNIQUEIDENTIFIER NOT NULL, Title NVARCHAR(200) NOT NULL, Status NVARCHAR(20) NOT NULL DEFAULT 'Scheduled', DurationMinutes INT NOT NULL DEFAULT 40, MaxStudents INT NOT NULL DEFAULT 3, BoardSessionId UNIQUEIDENTIFIER NOT NULL, RoomName NVARCHAR(100) NOT NULL, CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), StartedAt DATETIME2 NULL, EndsAt DATETIME2 NULL, EndedAt DATETIME2 NULL, EndReason NVARCHAR(30) NULL, Warned5 BIT NOT NULL DEFAULT 0, Warned2 BIT NOT NULL DEFAULT 0, IsActive BIT NOT NULL DEFAULT 1, CONSTRAINT PK_LiveClass PRIMARY KEY (Id))",
                "IF OBJECT_ID('LiveClass', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_LiveClass_Status' AND object_id = OBJECT_ID('LiveClass')) CREATE INDEX IX_LiveClass_Status ON LiveClass(Status, SchoolId)",
                "IF OBJECT_ID('LiveClass', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_LiveClass_Teacher' AND object_id = OBJECT_ID('LiveClass')) CREATE INDEX IX_LiveClass_Teacher ON LiveClass(TeacherId, CreatedAt DESC)",
                "IF OBJECT_ID('LiveClass', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_LiveClass_Lesson' AND object_id = OBJECT_ID('LiveClass')) CREATE INDEX IX_LiveClass_Lesson ON LiveClass(LessonId, Status)",
                // Scheduled live classes: a fixed time slot the students can see. Null on classes started on the spot.
                "IF OBJECT_ID('LiveClass', 'U') IS NOT NULL AND COL_LENGTH('LiveClass', 'ScheduledStart') IS NULL ALTER TABLE LiveClass ADD ScheduledStart DATETIME2 NULL",
                "IF OBJECT_ID('LiveClass', 'U') IS NOT NULL AND COL_LENGTH('LiveClass', 'ScheduledEnd') IS NULL ALTER TABLE LiveClass ADD ScheduledEnd DATETIME2 NULL",
                "IF OBJECT_ID('LiveClass', 'U') IS NOT NULL AND COL_LENGTH('LiveClass', 'ScheduleNotifiedAt') IS NULL ALTER TABLE LiveClass ADD ScheduleNotifiedAt DATETIME2 NULL",
                "IF OBJECT_ID('LiveClass', 'U') IS NOT NULL AND COL_LENGTH('LiveClass', 'QuizCode') IS NULL ALTER TABLE LiveClass ADD QuizCode NVARCHAR(50) NULL",
                "IF OBJECT_ID('LiveClassStudent', 'U') IS NULL CREATE TABLE LiveClassStudent (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), LiveClassId UNIQUEIDENTIFIER NOT NULL, StudentId UNIQUEIDENTIFIER NOT NULL, SchoolId UNIQUEIDENTIFIER NOT NULL, FirstJoinedAt DATETIME2 NULL, LastLeftAt DATETIME2 NULL, JoinCount INT NOT NULL DEFAULT 0, CanSpeak BIT NOT NULL DEFAULT 0, CONSTRAINT PK_LiveClassStudent PRIMARY KEY (Id))",
                "IF OBJECT_ID('LiveClassStudent', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_LiveClassStudent' AND object_id = OBJECT_ID('LiveClassStudent')) CREATE UNIQUE INDEX UQ_LiveClassStudent ON LiveClassStudent(LiveClassId, StudentId)",
                "IF OBJECT_ID('LiveClassStudent', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_LiveClassStudent_Student' AND object_id = OBJECT_ID('LiveClassStudent')) CREATE INDEX IX_LiveClassStudent_Student ON LiveClassStudent(StudentId, LiveClassId)",

                // Supporting indexes for the "My Courses" quiz/assessment ranking stored procedures below.
                "IF OBJECT_ID('AssessmentAssignment', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AssessmentAssignment_AssessmentId_Active' AND object_id = OBJECT_ID('AssessmentAssignment')) CREATE INDEX IX_AssessmentAssignment_AssessmentId_Active ON AssessmentAssignment(AssessmentId, IsActive) INCLUDE (TargetType, TargetId)",
                "IF OBJECT_ID('AssessmentAttempt', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AssessmentAttempt_AssessmentId_Status' AND object_id = OBJECT_ID('AssessmentAttempt')) CREATE INDEX IX_AssessmentAttempt_AssessmentId_Status ON AssessmentAttempt(AssessmentId, Status) INCLUDE (StudentId, FinalScorePercent, SchoolId)",
                "IF OBJECT_ID('ClassroomSubject', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ClassroomSubject_SubjectId_Active' AND object_id = OBJECT_ID('ClassroomSubject')) CREATE INDEX IX_ClassroomSubject_SubjectId_Active ON ClassroomSubject(SubjectId, IsActive) INCLUDE (ClassroomId, SchoolId)",
                "IF OBJECT_ID('StudentMinorSubject', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_StudentMinorSubject_SubjectId_Active' AND object_id = OBJECT_ID('StudentMinorSubject')) CREATE INDEX IX_StudentMinorSubject_SubjectId_Active ON StudentMinorSubject(SubjectId, IsActive) INCLUDE (StudentId, SchoolId)",

                // "My Courses" stored procedures (student self-service: subject list + per-subject quiz/assessment
                // rank, scoped to classmates for classroom-linked subjects, or other electors for minor subjects,
                // since Subjects is a flat per-school catalog shared across every classroom that teaches it).
                @"CREATE OR ALTER PROCEDURE usp_GetStudentMyCourses
                    @StudentId UNIQUEIDENTIFIER,
                    @SchoolId UNIQUEIDENTIFIER
                AS
                BEGIN
                    SET NOCOUNT ON;
                    SELECT
                        s.Id AS SubjectId,
                        s.Subject AS SubjectName,
                        CAST(CASE WHEN EXISTS (
                            SELECT 1 FROM StudentMinorSubject sms
                            WHERE sms.StudentId = @StudentId AND sms.SubjectId = s.Id
                            AND sms.IsActive = 1 AND sms.SchoolId = @SchoolId
                        ) THEN 1 ELSE 0 END AS BIT) AS IsMinorSubject
                    FROM Subjects s
                    WHERE s.SchoolId = @SchoolId AND s.IsActive = 1
                    AND s.Id IN (
                        SELECT cs.SubjectId
                        FROM StudentClassroom sc
                        JOIN ClassroomSubject cs ON cs.ClassroomId = sc.ClassroomId AND cs.IsActive = 1 AND cs.SchoolId = @SchoolId
                        WHERE sc.StudentId = @StudentId AND sc.IsActive = 1
                        UNION
                        SELECT sms.SubjectId FROM StudentMinorSubject sms
                        WHERE sms.StudentId = @StudentId AND sms.IsActive = 1 AND sms.SchoolId = @SchoolId
                    )
                    ORDER BY s.Subject;
                END",

                @"CREATE OR ALTER PROCEDURE usp_GetStudentSubjectPerformance
                    @StudentId UNIQUEIDENTIFIER,
                    @SubjectId UNIQUEIDENTIFIER,
                    @SchoolId UNIQUEIDENTIFIER
                AS
                BEGIN
                    SET NOCOUNT ON;

                    -- Result set 1: subject name (empty = not found/wrong school) + enrollment flag
                    SELECT
                        s.Subject AS SubjectName,
                        CAST(CASE WHEN EXISTS (
                            SELECT 1 FROM ClassroomSubject cs
                            JOIN StudentClassroom sc ON sc.ClassroomId = cs.ClassroomId AND sc.IsActive = 1
                            WHERE cs.SubjectId = @SubjectId AND cs.IsActive = 1 AND cs.SchoolId = @SchoolId
                            AND sc.StudentId = @StudentId
                            UNION ALL
                            SELECT 1 FROM StudentMinorSubject sms
                            WHERE sms.SubjectId = @SubjectId AND sms.StudentId = @StudentId
                            AND sms.IsActive = 1 AND sms.SchoolId = @SchoolId
                        ) THEN 1 ELSE 0 END AS BIT) AS IsEnrolled
                    FROM Subjects s
                    WHERE s.Id = @SubjectId AND s.SchoolId = @SchoolId AND s.IsActive = 1;

                    DECLARE @ClassroomId UNIQUEIDENTIFIER;
                    SELECT TOP 1 @ClassroomId = ClassroomId FROM StudentClassroom
                    WHERE StudentId = @StudentId AND IsActive = 1;

                    DECLARE @IsCore BIT = 0;
                    IF @ClassroomId IS NOT NULL AND EXISTS (
                        SELECT 1 FROM ClassroomSubject
                        WHERE ClassroomId = @ClassroomId AND SubjectId = @SubjectId AND IsActive = 1 AND SchoolId = @SchoolId
                    )
                        SET @IsCore = 1;

                    -- Result set 2: quiz rank — classmates in the same classroom if this is a
                    -- classroom-linked (core) subject, otherwise other electors of it school-wide
                    IF @IsCore = 1
                        SELECT
                            qa.StudentId,
                            AVG(qa.FinalScorePercent) AS AvgScore,
                            COUNT(*) AS AttemptCount,
                            RANK() OVER (ORDER BY AVG(qa.FinalScorePercent) DESC) AS Position,
                            COUNT(*) OVER () AS TotalStudents
                        FROM QuizAttempt qa WITH (NOLOCK)
                        JOIN LessonContent lc WITH (NOLOCK) ON lc.Id = qa.LessonId
                        WHERE lc.SubjectId = @SubjectId
                          AND lc.ClassroomId = @ClassroomId
                          AND qa.SchoolId = @SchoolId
                          AND qa.Status IN ('Submitted','PartiallyGraded','FullyGraded')
                          AND qa.FinalScorePercent IS NOT NULL
                        GROUP BY qa.StudentId
                        ORDER BY Position;
                    ELSE
                        SELECT
                            qa.StudentId,
                            AVG(qa.FinalScorePercent) AS AvgScore,
                            COUNT(*) AS AttemptCount,
                            RANK() OVER (ORDER BY AVG(qa.FinalScorePercent) DESC) AS Position,
                            COUNT(*) OVER () AS TotalStudents
                        FROM QuizAttempt qa WITH (NOLOCK)
                        JOIN LessonContent lc WITH (NOLOCK) ON lc.Id = qa.LessonId
                        WHERE lc.SubjectId = @SubjectId
                          AND qa.SchoolId = @SchoolId
                          AND qa.Status IN ('Submitted','PartiallyGraded','FullyGraded')
                          AND qa.FinalScorePercent IS NOT NULL
                          AND qa.StudentId IN (
                              SELECT StudentId FROM StudentMinorSubject
                              WHERE SubjectId = @SubjectId AND IsActive = 1 AND SchoolId = @SchoolId
                          )
                        GROUP BY qa.StudentId
                        ORDER BY Position;

                    -- Resolve which assessments belong to this subject: direct Subject assignment,
                    -- a Classroom assignment where that classroom teaches the subject, or (for
                    -- individually-targeted assessments, ~34% of real assignments) via the subject
                    -- of the questions actually attached to the assessment.
                    DECLARE @RelevantAssessments TABLE (AssessmentId UNIQUEIDENTIFIER PRIMARY KEY);
                    INSERT INTO @RelevantAssessments
                    SELECT DISTINCT a.Id
                    FROM Assessments a WITH (NOLOCK)
                    JOIN AssessmentAssignment asg WITH (NOLOCK) ON asg.AssessmentId = a.Id AND asg.IsActive = 1
                    WHERE a.SchoolId = @SchoolId AND a.IsActive = 1
                    AND (
                        (asg.TargetType = 'Subject' AND asg.TargetId = @SubjectId)
                        OR (asg.TargetType = 'Classroom' AND asg.TargetId IN (
                            SELECT ClassroomId FROM ClassroomSubject
                            WHERE SubjectId = @SubjectId AND IsActive = 1 AND SchoolId = @SchoolId
                        ))
                        OR (asg.TargetType = 'Student' AND EXISTS (
                            SELECT 1 FROM AssessmentQuestion aq WITH (NOLOCK)
                            JOIN Questions q WITH (NOLOCK) ON q.Id = aq.QuestionId
                            WHERE aq.AssessmentId = a.Id AND aq.IsActive = 1 AND q.SubjectId = @SubjectId
                        ))
                    );

                    -- Result set 3: assessment rank — same classmates-vs-school-wide split as quiz
                    IF @IsCore = 1
                        SELECT
                            aa.StudentId,
                            AVG(aa.FinalScorePercent) AS AvgScore,
                            COUNT(*) AS AttemptCount,
                            RANK() OVER (ORDER BY AVG(aa.FinalScorePercent) DESC) AS Position,
                            COUNT(*) OVER () AS TotalStudents
                        FROM AssessmentAttempt aa WITH (NOLOCK)
                        JOIN StudentClassroom sc WITH (NOLOCK) ON sc.StudentId = aa.StudentId AND sc.ClassroomId = @ClassroomId AND sc.IsActive = 1
                        WHERE aa.SchoolId = @SchoolId
                          AND aa.Status IN ('Submitted','PartiallyGraded','FullyGraded')
                          AND aa.FinalScorePercent IS NOT NULL
                          AND aa.AssessmentId IN (SELECT AssessmentId FROM @RelevantAssessments)
                        GROUP BY aa.StudentId
                        ORDER BY Position;
                    ELSE
                        SELECT
                            aa.StudentId,
                            AVG(aa.FinalScorePercent) AS AvgScore,
                            COUNT(*) AS AttemptCount,
                            RANK() OVER (ORDER BY AVG(aa.FinalScorePercent) DESC) AS Position,
                            COUNT(*) OVER () AS TotalStudents
                        FROM AssessmentAttempt aa WITH (NOLOCK)
                        WHERE aa.SchoolId = @SchoolId
                          AND aa.Status IN ('Submitted','PartiallyGraded','FullyGraded')
                          AND aa.FinalScorePercent IS NOT NULL
                          AND aa.AssessmentId IN (SELECT AssessmentId FROM @RelevantAssessments)
                          AND aa.StudentId IN (
                              SELECT StudentId FROM StudentMinorSubject
                              WHERE SubjectId = @SubjectId AND IsActive = 1 AND SchoolId = @SchoolId
                          )
                        GROUP BY aa.StudentId
                        ORDER BY Position;
                END",

                // Student study groups — core tables only (group + membership). Content
                // submission and approval routing are a separate, not-yet-built phase of
                // this feature; Status/approval columns exist now so no later migration
                // is needed once that phase lands.
                "IF OBJECT_ID('StudentGroup', 'U') IS NULL CREATE TABLE StudentGroup (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), SchoolId UNIQUEIDENTIFIER NOT NULL, ClassroomId UNIQUEIDENTIFIER NOT NULL, Name NVARCHAR(200) NOT NULL, Status NVARCHAR(50) NOT NULL DEFAULT 'PendingApproval', CreatedBy UNIQUEIDENTIFIER NOT NULL, CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), ApprovedBy UNIQUEIDENTIFIER NULL, ApprovedAt DATETIME2 NULL, RejectedBy UNIQUEIDENTIFIER NULL, RejectionReason NVARCHAR(500) NULL, ModifiedAt DATETIME2 NULL, IsActive BIT NOT NULL DEFAULT 1, CONSTRAINT PK_StudentGroup PRIMARY KEY (Id))",
                "IF OBJECT_ID('StudentGroup', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_StudentGroup_ClassroomId' AND object_id = OBJECT_ID('StudentGroup')) CREATE INDEX IX_StudentGroup_ClassroomId ON StudentGroup(ClassroomId) WHERE IsActive = 1",
                "IF OBJECT_ID('StudentGroup', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_StudentGroup_CreatedBy' AND object_id = OBJECT_ID('StudentGroup')) CREATE INDEX IX_StudentGroup_CreatedBy ON StudentGroup(CreatedBy) WHERE IsActive = 1",
                "IF OBJECT_ID('StudentGroupMember', 'U') IS NULL CREATE TABLE StudentGroupMember (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), GroupId UNIQUEIDENTIFIER NOT NULL, StudentId UNIQUEIDENTIFIER NOT NULL, SchoolId UNIQUEIDENTIFIER NOT NULL, InvitedBy UNIQUEIDENTIFIER NOT NULL, CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), IsActive BIT NOT NULL DEFAULT 1, CONSTRAINT PK_StudentGroupMember PRIMARY KEY (Id))",
                "IF OBJECT_ID('StudentGroupMember', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_StudentGroupMember_Group_Student_Active' AND object_id = OBJECT_ID('StudentGroupMember')) CREATE UNIQUE INDEX UQ_StudentGroupMember_Group_Student_Active ON StudentGroupMember(GroupId, StudentId) WHERE IsActive = 1",
                "IF OBJECT_ID('StudentGroupMember', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_StudentGroupMember_GroupId' AND object_id = OBJECT_ID('StudentGroupMember')) CREATE INDEX IX_StudentGroupMember_GroupId ON StudentGroupMember(GroupId) WHERE IsActive = 1",
                "IF OBJECT_ID('StudentGroupMember', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_StudentGroupMember_StudentId' AND object_id = OBJECT_ID('StudentGroupMember')) CREATE INDEX IX_StudentGroupMember_StudentId ON StudentGroupMember(StudentId) WHERE IsActive = 1",

                // Email-confirmed password change for non-Student roles — updatePassword stores
                // the intended new hash here instead of applying it immediately; the account's
                // registered email must confirm via token before it takes effect. Students are
                // exempt (same self-service email flow they're already excluded from elsewhere).
                "IF OBJECT_ID('PasswordChangeConfirmation', 'U') IS NULL CREATE TABLE PasswordChangeConfirmation (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), UserId UNIQUEIDENTIFIER NOT NULL, SchoolId UNIQUEIDENTIFIER NOT NULL, Token NVARCHAR(200) NOT NULL, PendingHashPassword NVARCHAR(200) NOT NULL, CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), ExpiresAt DATETIME2 NOT NULL, IsUsed BIT NOT NULL DEFAULT 0, CONSTRAINT PK_PasswordChangeConfirmation PRIMARY KEY (Id))",
                "IF OBJECT_ID('PasswordChangeConfirmation', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_PasswordChangeConfirmation_Token' AND object_id = OBJECT_ID('PasswordChangeConfirmation')) CREATE UNIQUE INDEX UQ_PasswordChangeConfirmation_Token ON PasswordChangeConfirmation(Token)",
                "IF OBJECT_ID('PasswordChangeConfirmation', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PasswordChangeConfirmation_UserId' AND object_id = OBJECT_ID('PasswordChangeConfirmation')) CREATE INDEX IX_PasswordChangeConfirmation_UserId ON PasswordChangeConfirmation(UserId)",

                // Student group content — the "drop content" phase of the study group feature.
                // Mirrors LessonContent/LessonMedia's shape; each submission goes through its
                // own ClassTeacher/HeadTeacher approval (OperationType.SubmitGroupContent)
                // before other group members (not the creator) can see it.
                "IF OBJECT_ID('GroupLessonContent', 'U') IS NULL CREATE TABLE GroupLessonContent (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), SchoolId UNIQUEIDENTIFIER NOT NULL, GroupId UNIQUEIDENTIFIER NOT NULL, SubjectId UNIQUEIDENTIFIER NOT NULL, TopicId UNIQUEIDENTIFIER NULL, SubTopic NVARCHAR(200) NULL, Aim NVARCHAR(500) NOT NULL, Description NVARCHAR(2000) NOT NULL, Status NVARCHAR(50) NOT NULL DEFAULT 'PendingApproval', CreatedBy UNIQUEIDENTIFIER NOT NULL, ApprovedBy UNIQUEIDENTIFIER NULL, ApprovedAt DATETIME2 NULL, RejectedBy UNIQUEIDENTIFIER NULL, RejectionReason NVARCHAR(500) NULL, CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), ModifiedAt DATETIME2 NULL, CONSTRAINT PK_GroupLessonContent PRIMARY KEY (Id))",
                "IF OBJECT_ID('GroupLessonContent', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_GroupLessonContent_GroupId' AND object_id = OBJECT_ID('GroupLessonContent')) CREATE INDEX IX_GroupLessonContent_GroupId ON GroupLessonContent(GroupId)",
                "IF OBJECT_ID('GroupLessonContent', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_GroupLessonContent_CreatedBy' AND object_id = OBJECT_ID('GroupLessonContent')) CREATE INDEX IX_GroupLessonContent_CreatedBy ON GroupLessonContent(CreatedBy)",

                // A student writing an essay-style text response directly, with no
                // board recording and no attached media — a third valid content
                // shape alongside media/board, not a replacement for Description
                // (which stays a short blurb, capped at 2000 chars).
                "IF OBJECT_ID('GroupLessonContent', 'U') IS NOT NULL AND COL_LENGTH('GroupLessonContent', 'TextContent') IS NULL ALTER TABLE GroupLessonContent ADD TextContent NVARCHAR(MAX) NULL",
                "IF OBJECT_ID('GroupLessonMedia', 'U') IS NULL CREATE TABLE GroupLessonMedia (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), GroupContentId UNIQUEIDENTIFIER NOT NULL, SchoolId UNIQUEIDENTIFIER NOT NULL, FileName NVARCHAR(300) NOT NULL, OriginalFileName NVARCHAR(300) NOT NULL, FileExtension NVARCHAR(20) NOT NULL, MediaType NVARCHAR(50) NOT NULL, FileSizeBytes BIGINT NOT NULL DEFAULT 0, CloudinaryUrl NVARCHAR(1000) NOT NULL, PublicId NVARCHAR(500) NOT NULL, Duration INT NULL, Status NVARCHAR(50) NOT NULL DEFAULT 'Ready', DisplayOrder INT NOT NULL DEFAULT 1, CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), IsActive BIT NOT NULL DEFAULT 1, MetaData NVARCHAR(MAX) NULL, CONSTRAINT PK_GroupLessonMedia PRIMARY KEY (Id))",
                "IF OBJECT_ID('GroupLessonMedia', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_GroupLessonMedia_GroupContentId' AND object_id = OBJECT_ID('GroupLessonMedia')) CREATE INDEX IX_GroupLessonMedia_GroupContentId ON GroupLessonMedia(GroupContentId) WHERE IsActive = 1",

                // Questions.Title was NVARCHAR(500) — too small for long-form theory/
                // practical exam questions, where the "title" the frontend sends is the
                // full question text (the same content also goes into TextContent, which
                // is NVARCHAR(MAX)). Caused "String or binary data would be truncated" on
                // /api/questions/batch for any question over 500 characters.
                @"IF OBJECT_ID('Questions', 'U') IS NOT NULL AND EXISTS (
                    SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS
                    WHERE TABLE_NAME = 'Questions' AND COLUMN_NAME = 'Title' AND CHARACTER_MAXIMUM_LENGTH <> -1)
                  ALTER TABLE Questions ALTER COLUMN Title NVARCHAR(MAX) NOT NULL",

                // Staff-initiated password reset for a locked-out/forgotten-password
                // student (students have no self-service forgot-password path by
                // design). RequirePasswordChange forces the SAME "set your own
                // password" completion flow already used for first-time login
                // (update-password/newUser) — the temp password only ever works to
                // get to that screen, never as an ongoing password.
                "IF OBJECT_ID('Users', 'U') IS NOT NULL AND COL_LENGTH('Users', 'RequirePasswordChange') IS NULL ALTER TABLE Users ADD RequirePasswordChange BIT NOT NULL DEFAULT 0",

                // Temp password is only valid for 1 hour after a staff-initiated
                // reset — past that, login rejects it outright rather than letting
                // an unused reset sit as a standing valid credential forever.
                "IF OBJECT_ID('Users', 'U') IS NOT NULL AND COL_LENGTH('Users', 'PasswordResetExpiresAt') IS NULL ALTER TABLE Users ADD PasswordResetExpiresAt DATETIME2 NULL",

                // Audit trail: which staff member reset which student's password, and
                // when — so a school can tell a legitimate reset from someone
                // impersonating a student to get another student's account reset.
                "IF OBJECT_ID('StudentPasswordResetLog', 'U') IS NULL CREATE TABLE StudentPasswordResetLog (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), StudentId UNIQUEIDENTIFIER NOT NULL, SchoolId UNIQUEIDENTIFIER NOT NULL, ResetBy UNIQUEIDENTIFIER NOT NULL, ResetByName NVARCHAR(200) NOT NULL, ResetByRole NVARCHAR(50) NOT NULL, CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), CONSTRAINT PK_StudentPasswordResetLog PRIMARY KEY (Id))",
                "IF OBJECT_ID('StudentPasswordResetLog', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_StudentPasswordResetLog_StudentId' AND object_id = OBJECT_ID('StudentPasswordResetLog')) CREATE INDEX IX_StudentPasswordResetLog_StudentId ON StudentPasswordResetLog(StudentId)",

                // In-app notifications (fan-out-on-write: one row per recipient).
                // IsDelivered = shown once as a popup (e.g. right after login);
                // IsRead = explicitly opened/dismissed. A notification a student
                // never noticed stays in their list until read — it doesn't
                // vanish just because they logged in again.
                "IF OBJECT_ID('Notification', 'U') IS NULL CREATE TABLE Notification (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), SchoolId UNIQUEIDENTIFIER NOT NULL, RecipientId UNIQUEIDENTIFIER NOT NULL, Type NVARCHAR(50) NOT NULL, Title NVARCHAR(200) NOT NULL, Body NVARCHAR(1000) NOT NULL, EntityType NVARCHAR(50) NULL, EntityId UNIQUEIDENTIFIER NULL, IsDelivered BIT NOT NULL DEFAULT 0, IsRead BIT NOT NULL DEFAULT 0, CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(), ReadAt DATETIME2 NULL, CONSTRAINT PK_Notification PRIMARY KEY (Id))",
                "IF OBJECT_ID('Notification', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Notification_Recipient' AND object_id = OBJECT_ID('Notification')) CREATE INDEX IX_Notification_Recipient ON Notification(RecipientId, CreatedAt DESC)",

                // Run history for the periodic 24h IHostedService workers (performance
                // aggregation, admin dashboard aggregation) — NOT Hangfire, which
                // already tracks its own jobs in its own SQL schema. Answers "did
                // today's aggregation actually run, when, how long did it take, did
                // it fail" without having to grep raw log files for it.
                "IF OBJECT_ID('BackgroundJobRun', 'U') IS NULL CREATE TABLE BackgroundJobRun (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), JobName NVARCHAR(100) NOT NULL, StartedAt DATETIME2 NOT NULL, CompletedAt DATETIME2 NULL, DurationMs BIGINT NULL, Status NVARCHAR(20) NOT NULL DEFAULT 'Running', ErrorMessage NVARCHAR(MAX) NULL, Details NVARCHAR(MAX) NULL, CONSTRAINT PK_BackgroundJobRun PRIMARY KEY (Id))",
                "IF OBJECT_ID('BackgroundJobRun', 'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BackgroundJobRun_JobName' AND object_id = OBJECT_ID('BackgroundJobRun')) CREATE INDEX IX_BackgroundJobRun_JobName ON BackgroundJobRun(JobName, StartedAt DESC)",

                // LessonContent.Aim was nvarchar(500) — SubmitLessonViewModel's
                // matching [StringLength(500)] has been removed so teachers can write
                // longer lesson aims/objectives, but the column itself must be widened
                // too or a longer submission just fails at the DB with a truncation
                // error instead of the old 400. max_length = -1 means already MAX.
                @"IF EXISTS (SELECT 1 FROM sys.columns c JOIN sys.types t ON c.user_type_id = t.user_type_id
                             WHERE c.object_id = OBJECT_ID('LessonContent') AND c.name = 'Aim' AND c.max_length <> -1)
                  ALTER TABLE LessonContent ALTER COLUMN Aim NVARCHAR(MAX) NOT NULL",

                // Admin-only question bank tier: a question tagged IsAdminOnly=1 is
                // extracted/created by an Administrator/SuperAdministrator and is never
                // visible to teachers (in browse/listing, single-fetch, or when picking
                // QuestionIds for a quiz/assessment) — lets admins independently verify
                // whether students truly understand a topic, using questions the
                // teacher's own (exhaustible) pool never exposed. Defaults to 0 so every
                // existing row and every ordinary teacher-created row is unaffected.
                "IF OBJECT_ID('Questions', 'U') IS NOT NULL AND COL_LENGTH('Questions', 'IsAdminOnly') IS NULL ALTER TABLE Questions ADD IsAdminOnly BIT NOT NULL DEFAULT 0",

                // Captured once at job-submit time (from the submitter's role) so the
                // background AI-extraction worker knows whether to tag the Questions
                // rows it inserts for this job as admin-only.
                "IF OBJECT_ID('QuestionJob', 'U') IS NOT NULL AND COL_LENGTH('QuestionJob', 'IsAdminOnly') IS NULL ALTER TABLE QuestionJob ADD IsAdminOnly BIT NOT NULL DEFAULT 0"
            };

            await using var connection = new SqlConnection(connStr);
            await connection.OpenAsync(cancellationToken);

            foreach (var migrationSql in schemaMigrations)
            {
                try
                {
                    await using var cmd = new SqlCommand(migrationSql, connection);
                    cmd.CommandTimeout = 120;
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                    Log.Information("DatabaseInitializer: Schema migration applied: {Sql}", migrationSql);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "DatabaseInitializer: Schema migration skipped (may already exist): {Sql}", migrationSql);
                }
            }

            // One-time backfill: scanned questions were saved with Title = '' (only
            // QuestionHtml carried real content — see QuestionJobService), so the
            // question list screen had nothing to show and displayed "Untitled".
            // Self-limiting: once every row has a real title, the SELECT finds
            // nothing and this is a no-op on every subsequent startup.
            try
            {
                var toBackfill = new List<(Guid Id, string Html)>();

                await using (var selectCmd = new SqlCommand(
                    @"SELECT Id, QuestionHtml FROM Questions
                      WHERE (Title IS NULL OR Title = '' OR Title LIKE '{{image:%')
                      AND QuestionHtml IS NOT NULL AND QuestionHtml <> ''",
                    connection))
                await using (var titleReader = await selectCmd.ExecuteReaderAsync(cancellationToken))
                {
                    while (await titleReader.ReadAsync(cancellationToken))
                    {
                        toBackfill.Add((titleReader.GetGuid(0), titleReader.GetString(1)));
                    }
                }

                foreach (var (id, html) in toBackfill)
                {
                    var derivedTitle = DeriveTitleFromHtml(html);
                    if (string.IsNullOrEmpty(derivedTitle)) continue;

                    await using var updateCmd = new SqlCommand(
                        "UPDATE Questions SET Title = @Title WHERE Id = @Id", connection);
                    updateCmd.Parameters.AddWithValue("@Title", derivedTitle);
                    updateCmd.Parameters.AddWithValue("@Id", id);
                    await updateCmd.ExecuteNonQueryAsync(cancellationToken);
                }

                if (toBackfill.Count > 0)
                {
                    Log.Information(
                        "DatabaseInitializer: Backfilled Title for {Count} scanned question(s) from QuestionHtml",
                        toBackfill.Count);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "DatabaseInitializer: Question title backfill failed (non-fatal).");
            }

            // One-time backfill: every AttendanceSession ever created was left
            // Status=0 (Open) forever because no teacher ever called the explicit
            // "end session" endpoint (scanning now auto-closes sessions going
            // forward, but this recovers historical sessions that already have
            // real scans). Self-limiting: once no Open session has a scan, this
            // UPDATE affects 0 rows on every subsequent startup.
            try
            {
                await using var backfillCmd = new SqlCommand(
                    @"UPDATE s SET Status = 1, EndedAt = latestRecord.LastAttendedAt, ModifiedDate = CONVERT(VARCHAR, GETUTCDATE(), 120)
                      FROM AttendanceSession s
                      CROSS APPLY (
                          SELECT MAX(AttendedAt) AS LastAttendedAt
                          FROM AttendanceRecord
                          WHERE SessionId = s.Id AND IsActive = 1
                      ) latestRecord
                      WHERE s.Status = 0 AND latestRecord.LastAttendedAt IS NOT NULL",
                    connection);
                backfillCmd.CommandTimeout = 120;
                var rowsClosed = await backfillCmd.ExecuteNonQueryAsync(cancellationToken);

                if (rowsClosed > 0)
                {
                    Log.Information(
                        "DatabaseInitializer: Backfilled Status=Closed for {Count} stuck-open AttendanceSession row(s) with real scans",
                        rowsClosed);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "DatabaseInitializer: AttendanceSession backfill failed (non-fatal).");
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "DatabaseInitializer: Schema migration block failed (non-fatal).");
        }
    }

    // Mirrors QuestionJobService.DeriveTitleFromHtml — kept in sync manually since
    // this project has no dependency on TeachHub.QuestionBank.
    private static string DeriveTitleFromHtml(string? html)
    {
        const int maxLength = 150;

        if (string.IsNullOrWhiteSpace(html))
            return string.Empty;

        var text = Regex.Replace(html, "<[^>]+>", " ");
        text = System.Net.WebUtility.HtmlDecode(text);
        text = Regex.Replace(text, @"\{\{\s*image\s*:[^}]*\}\}", " ", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\s+", " ").Trim();

        if (text.Length == 0)
            return "Image-based question";

        if (text.Length <= maxLength)
            return text;

        return text.Substring(0, maxLength).TrimEnd() + "…";
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
