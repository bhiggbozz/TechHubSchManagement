using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Serilog;
using Serilog.Context;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TechHub.Core;
using TechHub.Core.Entities;
using TechHub.Core.Entities.Board;
using TechHub.Core.Enum;
using TechHub.Core.Model;
using TechHub.Core.ViewModel.classroom;
using TechHub.Service.Interface;
using TechHub.Service.Service.DatabaseService;

namespace TechHub.Service.Service;

public class AssessmentService : IAssessmentService
{
    private readonly ICommandRespository<Assessments> _assessmentCommand;
    private readonly ICommandRespository<AssessmentConfig> _configCommand;
    private readonly ICommandRespository<AssessmentQuestion> _questionCommand;
    private readonly ICommandRespository<AssessmentAssignment> _assignmentCommand;
    private readonly ICommandRespository<AssessmentAttempt> _attemptCommand;
    private readonly ICommandRespository<AssessmentAttemptAnswer> _answerCommand;
    // private readonly ICommandRespository<AssessmentAttemptAnswerBoard> _answerBoardCommand;
    private readonly IQueryRepository<Assessments> _assessmentQuery;
    private readonly IQueryRepository<AssessmentConfig> _configQuery;
    private readonly IQueryRepository<AssessmentAttempt> _attemptQuery;
    private readonly IQueryRepository<AssessmentAttemptAnswer> _answerQuery;
    private readonly IDbTransactionScopeFactory _dbTransactionScopeFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger _logger;
    private readonly string _connString;
    private readonly IBoardSessionRepository _boardRepo;
    private readonly INotificationService _notificationService;
    private readonly IAcademicPeriodResolver _periods;

    public AssessmentService(
        ICommandRespository<Assessments> assessmentCommand,
        ICommandRespository<AssessmentConfig> configCommand,
        ICommandRespository<AssessmentQuestion> questionCommand,
        ICommandRespository<AssessmentAssignment> assignmentCommand,
        ICommandRespository<AssessmentAttempt> attemptCommand,
        ICommandRespository<AssessmentAttemptAnswer> answerCommand,
        // ICommandRespository<AssessmentAttemptAnswerBoard> answerBoardCommand,
        IQueryRepository<Assessments> assessmentQuery,
        IQueryRepository<AssessmentConfig> configQuery,
        IQueryRepository<AssessmentAttempt> attemptQuery,
        IQueryRepository<AssessmentAttemptAnswer> answerQuery,
        IDbTransactionScopeFactory dbTransactionScopeFactory,
        IConfiguration configuration,
        ILogger logger,
        IBoardSessionRepository boardRepo,
        INotificationService notificationService,
        IAcademicPeriodResolver periods)
    {
        _assessmentCommand = assessmentCommand;
        _configCommand = configCommand;
        _questionCommand = questionCommand;
        _assignmentCommand = assignmentCommand;
        _attemptCommand = attemptCommand;
        _answerCommand = answerCommand;
        // _answerBoardCommand = answerBoardCommand;
        _assessmentQuery = assessmentQuery;
        _configQuery = configQuery;
        _attemptQuery = attemptQuery;
        _answerQuery = answerQuery;
        _dbTransactionScopeFactory = dbTransactionScopeFactory;
        _configuration = configuration;
        _logger = logger;
        _notificationService = notificationService;
        _periods = periods;
        _connString = _configuration.GetConnectionString("DbConnectionString") ?? string.Empty;
        _boardRepo = boardRepo;
    }

    // Row shape for GetAssessmentAnalytics' aggregate query — not a public DTO,
    // just an intermediate mapping target for Dapper.
    private class AggregateAttemptDto
    {
        public int TotalAttempts { get; set; }
        public int TotalStudents { get; set; }
        public decimal AverageScore { get; set; }
        public decimal PassRate { get; set; }
    }

    // Row shape for GetResult's ranking query — not a public DTO, just an
    // intermediate mapping target for Dapper.
    private class AssessmentRankRow
    {
        public Guid StudentId { get; set; }
        public int Position { get; set; }
        public int TotalStudents { get; set; }
    }

    private static BaseResponse Ok(string message, object? data = null) => new()
    {
        ResponseCode = ResponseCode.successful,
        ResponseMessage = message,
        Status = "successful",
        Data = data
    };

    private static BaseResponse Bad(string message, string code = ResponseCode.BadRequest) => new()
    {
        ResponseCode = code,
        ResponseMessage = message,
        Status = "failed",
        Data = null
    };

    // Matches TeachHub.QuestionBank's ClaimsHelper.IsAdmin (Administrator or
    // SuperAdministrator only) — kept as a local copy since TechHub.Service
    // doesn't reference the QuestionBank project.
    private static bool IsAdminRole(string? role) =>
        (role?.Replace(" ", "") ?? string.Empty).Equals("Administrator", StringComparison.OrdinalIgnoreCase)
        || (role?.Replace(" ", "") ?? string.Empty).Equals("SuperAdministrator", StringComparison.OrdinalIgnoreCase);

    // Blocks a non-admin from attaching a hidden admin-only question to their
    // own quiz/assessment even if they somehow obtained its QuestionId — the
    // browse/listing filter alone is cosmetic without this server-side check.
    private async Task<bool> ContainsAdminOnlyQuestionsAsync(IEnumerable<Guid> questionIds)
    {
        var ids = questionIds.Distinct().ToList();
        if (!ids.Any()) return false;

        using var conn = new SqlConnection(_connString);
        await conn.OpenAsync();

        var hiddenCount = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM Questions WHERE Id IN @Ids AND IsAdminOnly = 1",
            new { Ids = ids });

        return hiddenCount > 0;
    }

    private static decimal ResolveDifficultyMarks(AssessmentConfig? config, int difficultyLevel, decimal fallbackMarks)
    {
        if (config is null) return fallbackMarks;
        return difficultyLevel switch
        {
            1 => config.EasyMarks,
            2 => config.MediumMarks,
            3 => config.HardMarks,
            4 => config.ExamLevelMarks,
            _ => fallbackMarks
        };
    }

    // ═════════════════════════════════════════════════════════════════════
    // PARENT QUICK-ASSESSMENT — additive only. Nothing above this block or
    // below the closing marker is touched; these methods call the existing
    // CreateAssessment/AssignAssessment as-is, the same way any other caller
    // would, rather than reimplementing their internals.
    // ═════════════════════════════════════════════════════════════════════

    // Local copy of the same StudentParent ownership check AttendanceService
    // already has privately — intentionally not extracted/shared, so this
    // change never touches AttendanceService.cs.
    private async Task<bool> IsParentOfChildAsync(Guid parentId, Guid studentId, Guid schoolId)
    {
        using var conn = new SqlConnection(_connString);
        await conn.OpenAsync();

        var count = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM StudentParent WHERE ParentId = @ParentId AND StudentId = @StudentId AND SchoolId = @SchoolId AND IsActive = 1",
            new { ParentId = parentId, StudentId = studentId, SchoolId = schoolId });

        return count > 0;
    }

    private async Task<Guid?> ResolveChildClassroomIdAsync(Guid studentId)
    {
        using var conn = new SqlConnection(_connString);
        await conn.OpenAsync();

        return await conn.ExecuteScalarAsync<Guid?>(
            "SELECT TOP 1 ClassroomId FROM StudentClassroom WHERE StudentId = @StudentId AND IsActive = 1",
            new { StudentId = studentId });
    }

    private static string DifficultyLevelName(int level) => level switch
    {
        1 => "Easy",
        2 => "Medium",
        3 => "Hard",
        4 => "ExamLevel",
        _ => "Unknown"
    };

    private class TaughtTopicRow
    {
        public Guid TopicId { get; set; }
        public string TopicName { get; set; } = string.Empty;
        public Guid SubjectId { get; set; }
        public string SubjectName { get; set; } = string.Empty;
        public DateTime LastTaughtDate { get; set; }
        public int TimesTaught { get; set; }
    }

    public async Task<BaseResponse> GetTaughtTopicsForChildAsync(Guid studentId, DateTime fromDate, DateTime toDate, AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("RequestedBy", claims.UserId))
        {
            try
            {
                if (!Guid.TryParse(claims.UserId, out var parentId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                if (!await IsParentOfChildAsync(parentId, studentId, schoolId))
                    return Bad("You can only view topics for your own children", ResponseCode.Forbidden);

                var classroomId = await ResolveChildClassroomIdAsync(studentId);
                if (classroomId is null)
                    return Ok("No topics found", new { Topics = new List<TaughtTopicRow>() });

                using var conn = new SqlConnection(_connString);
                await conn.OpenAsync();

                var topics = await conn.QueryAsync<TaughtTopicRow>(@"
                    SELECT t.Id AS TopicId, t.Name AS TopicName, cp.SubjectId, s.Subject AS SubjectName,
                           MAX(cp.ScheduledDate) AS LastTaughtDate, COUNT(*) AS TimesTaught
                    FROM ClassPreparation cp
                    JOIN Topic t ON t.Id = cp.TopicId
                    JOIN Subjects s ON s.Id = cp.SubjectId
                    WHERE cp.SchoolId = @SchoolId AND cp.ClassroomId = @ClassroomId
                      AND cp.Status = 2 /* Approved */ AND cp.IsActive = 1
                      AND cp.ScheduledDate BETWEEN @FromDate AND @ToDate
                    GROUP BY t.Id, t.Name, cp.SubjectId, s.Subject
                    ORDER BY MAX(cp.ScheduledDate) DESC",
                    new { SchoolId = schoolId, ClassroomId = classroomId, FromDate = fromDate, ToDate = toDate });

                return Ok("Taught topics retrieved", new { Topics = topics.ToList() });
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error getting taught topics for child - StudentId: {StudentId}", studentId);
                return Bad("An error occurred while retrieving taught topics", ResponseCode.ErrorOccured);
            }
        }
    }

    public async Task<BaseResponse> GetQuestionAvailabilityAsync(Guid studentId, List<Guid> topicIds, AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("RequestedBy", claims.UserId))
        {
            try
            {
                if (!Guid.TryParse(claims.UserId, out var parentId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                if (!await IsParentOfChildAsync(parentId, studentId, schoolId))
                    return Bad("You can only view questions for your own children", ResponseCode.Forbidden);

                if (topicIds is null || !topicIds.Any())
                    return Bad("At least one topic is required");

                var classroomId = await ResolveChildClassroomIdAsync(studentId);
                if (classroomId is null)
                    return Bad("Child is not assigned to a classroom", ResponseCode.NotFound);

                using var conn = new SqlConnection(_connString);
                await conn.OpenAsync();

                var counts = (await conn.QueryAsync<(int DifficultyLevel, int AvailableCount)>(@"
                    SELECT DifficultyLevel, COUNT(*) AS AvailableCount
                    FROM Questions
                    WHERE SchoolId = @SchoolId AND ClassroomId = @ClassroomId AND TopicId IN @TopicIds
                      AND Status = 1 /* Published */ AND IsDeleted = 0 AND IsActive = 1 AND IsAdminOnly = 0
                    GROUP BY DifficultyLevel",
                    new { SchoolId = schoolId, ClassroomId = classroomId, TopicIds = topicIds.Distinct().ToList() }))
                    .ToDictionary(r => r.DifficultyLevel, r => r.AvailableCount);

                var byDifficulty = new[] { 1, 2, 3, 4 }.Select(level => new
                {
                    DifficultyLevel = level,
                    DifficultyLevelName = DifficultyLevelName(level),
                    AvailableCount = counts.TryGetValue(level, out var c) ? c : 0
                }).ToList();

                return Ok("Question availability retrieved", new { ByDifficulty = byDifficulty });
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error getting question availability for child - StudentId: {StudentId}", studentId);
                return Bad("An error occurred while retrieving question availability", ResponseCode.ErrorOccured);
            }
        }
    }

    public async Task<BaseResponse> CreateQuickAssessmentForChildAsync(Guid studentId, ParentQuickAssessmentViewModel model, AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("RequestedBy", claims.UserId))
        {
            try
            {
                if (model is null)
                    return Bad("Request data is required");

                if (!Guid.TryParse(claims.UserId, out var parentId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                if (!await IsParentOfChildAsync(parentId, studentId, schoolId))
                    return Bad("You can only set assessments for your own children", ResponseCode.Forbidden);

                if (model.TopicIds is null || !model.TopicIds.Any())
                    return Bad("At least one topic is required");
                if (model.DifficultySelections is null || !model.DifficultySelections.Any())
                    return Bad("At least one difficulty selection is required");

                var classroomId = await ResolveChildClassroomIdAsync(studentId);
                if (classroomId is null)
                    return Bad("Child is not assigned to a classroom", ResponseCode.NotFound);

                var topicIds = model.TopicIds.Distinct().ToList();

                using var conn = new SqlConnection(_connString);
                await conn.OpenAsync();

                var selectedQuestionIds = new List<Guid>();
                var byDifficultyResult = new List<object>();

                foreach (var selection in model.DifficultySelections)
                {
                    var requested = selection.Count;
                    var picked = requested > 0
                        ? (await conn.QueryAsync<Guid>(@"
                            SELECT TOP (@Count) Id FROM Questions
                            WHERE SchoolId = @SchoolId AND ClassroomId = @ClassroomId AND TopicId IN @TopicIds
                              AND DifficultyLevel = @Difficulty AND Status = 1 /* Published */
                              AND IsDeleted = 0 AND IsActive = 1 AND IsAdminOnly = 0
                            ORDER BY NEWID()",
                            new { Count = requested, SchoolId = schoolId, ClassroomId = classroomId, TopicIds = topicIds, Difficulty = selection.DifficultyLevel }))
                            .ToList()
                        : new List<Guid>();

                    selectedQuestionIds.AddRange(picked);
                    byDifficultyResult.Add(new
                    {
                        selection.DifficultyLevel,
                        DifficultyLevelName = DifficultyLevelName(selection.DifficultyLevel),
                        Requested = requested,
                        Included = picked.Count
                    });
                }

                if (!selectedQuestionIds.Any())
                    return Bad("No questions available for the selected topics/difficulties");

                var title = model.Title;
                if (string.IsNullOrWhiteSpace(title))
                {
                    var childFirstName = await conn.ExecuteScalarAsync<string?>(
                        "SELECT TOP 1 FirstName FROM Users WHERE Id = @StudentId", new { StudentId = studentId });
                    var topicNames = (await conn.QueryAsync<string>(
                        "SELECT Name FROM Topic WHERE Id IN @TopicIds", new { TopicIds = topicIds })).ToList();

                    title = $"{childFirstName ?? "Student"} — {string.Join(", ", topicNames)}".Trim();
                }

                var createModel = new CreateAssessmentViewModel
                {
                    Title = title,
                    Description = null,
                    TimeLimitMinutes = model.TimeLimitMinutes ?? 20,
                    ShuffleQuestions = true,
                    PassMarkPercent = model.PassMarkPercent ?? 50,
                    ShowResultImmediately = model.ShowResultImmediately ?? true,
                    ShowCorrectAnswers = model.ShowCorrectAnswers ?? true,
                    ExpiresAt = model.ExpiresAt,
                    QuestionIds = selectedQuestionIds
                };

                var createResult = await CreateAssessment(createModel, claims);
                if (createResult.ResponseCode != ResponseCode.successful)
                    return createResult;

                dynamic createdData = createResult.Data!;
                Guid assessmentId = createdData.AssessmentId;
                string code = createdData.Code;

                var assignResult = await AssignAssessment(new AssignAssessmentViewModel
                {
                    AssessmentId = assessmentId,
                    TargetType = "Student",
                    TargetIds = new List<Guid> { studentId }
                }, claims);

                if (assignResult.ResponseCode != ResponseCode.successful)
                    return assignResult;

                return Ok("Assessment created and assigned successfully", new
                {
                    AssessmentId = assessmentId,
                    Code = code,
                    Title = title,
                    TotalQuestions = selectedQuestionIds.Count,
                    ByDifficulty = byDifficultyResult
                });
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error creating quick assessment for child - StudentId: {StudentId}", studentId);
                return Bad("An error occurred while creating the assessment", ResponseCode.ErrorOccured);
            }
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    // END PARENT QUICK-ASSESSMENT
    // ═════════════════════════════════════════════════════════════════════

    public async Task<BaseResponse> CreateAssessment(CreateAssessmentViewModel model, AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("RequestedBy", claims.UserId))
        {
            try
            {
                if (model is null)
                    return Bad("Assessment data is required");

                if (!Guid.TryParse(claims.UserId, out var teacherId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                var now = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");
                var assessmentId = Guid.NewGuid();

                // Generate unique code
                string code;
                int retries = 0;
                do
                {
                    code = QuizService.QuizCodeGenerator.Generate("AS");
                    retries++;

                    var existing = await _assessmentQuery.SelectByColumns(
                        "SELECT TOP 1 Id FROM Assessments WHERE Code = @Code",
                        new Dictionary<string, object> { { "Code", code } });

                    if (existing is null) break;
                    if (retries > 10)
                        return Bad("Could not generate unique assessment code. Please try again.");
                }
                while (true);
				// Generate unique code
				
				do
				{
					code = QuizService.QuizCodeGenerator.Generate("AS");
					retries++;
					var existing = await _assessmentQuery.Get($@"
                        SELECT TOP 1 Id FROM Assessments
                        WHERE Code = '{code}' AND IsActive = 1");
					if (existing is null) break;
					if (retries > 10)
						return Bad("Could not generate unique assessment code. Please try again.");
				}
				while (true);

                if (model.QuestionIds.Any() && !IsAdminRole(claims.Role)
                    && await ContainsAdminOnlyQuestionsAsync(model.QuestionIds))
                {
                    return Bad("One or more selected questions are unavailable");
                }

                using var scope = _dbTransactionScopeFactory.Create("DbConnectionString");
                try
                {
                    var assessmentDict = new Dictionary<string, object>
                    {
                        { "Id", assessmentId },
                        { "Code", code },
                        { "Title", model.Title.Trim() },
                        { "Description", model.Description?.Trim() ?? (object)DBNull.Value },
                        { "SchoolId", schoolId },
                        { "CreatedByUserId", teacherId },
                        { "CreatedAt", now },
                        { "UpdatedAt", now }
                    };
                    (await _periods.ResolveNowAsync(schoolId)).ApplyTo(assessmentDict);
                    await _assessmentCommand.Create(scope.Transaction, scope.Connection, assessmentDict);

                    var configId = Guid.NewGuid();
                    await _configCommand.Create(scope.Transaction, scope.Connection, new Dictionary<string, object>
                    {
                        { "Id", configId },
                        { "AssessmentId", assessmentId },
                        { "TimeLimitMinutes", model.TimeLimitMinutes },
                        { "ShuffleQuestions", model.ShuffleQuestions },
                        { "PassMarkPercent", model.PassMarkPercent },
                        { "ShowResultImmediately", model.ShowResultImmediately },
                        { "ShowCorrectAnswers", model.ShowCorrectAnswers },
                        { "ExpiresAt", (object?)model.ExpiresAt ?? DBNull.Value },
                        { "EasyMarks", model.EasyMarks },
                        { "MediumMarks", model.MediumMarks },
                        { "HardMarks", model.HardMarks },
                        { "ExamLevelMarks", model.ExamLevelMarks },
                        { "CreatedBy", teacherId },
                        { "CreationDate", now },
                        { "ModifiedDate", now },
                        { "IsActive", true }
                    });

                    if (model.QuestionIds.Any())
                    {
                        var distinctQuestionIds = model.QuestionIds.Distinct().ToList();
                        var questions = distinctQuestionIds.Select((qid, idx) => new Dictionary<string, object>
                        {
                            { "Id", Guid.NewGuid() },
                            { "AssessmentId", assessmentId },
                            { "QuestionId", qid },
                            { "SchoolId", schoolId },
                            { "DisplayOrder", idx + 1 },
                            { "CreatedAt", now },
                            { "IsActive", true }
                        }).ToList();

                        await _questionCommand.CreateBatchAsync(scope.Transaction, scope.Connection, questions);
                    }

                    await scope.CommitAsync();
                }
                catch (Exception ex)
                {
                    try { await scope.RollbackAsync(); } catch { }
                    throw;
                }

                _logger.Information(
                    "Assessment created - Id: {Id}, Code: {Code}, Title: {Title}",
                    assessmentId, code, model.Title);

                return Ok("Assessment created successfully", new
                {
                    AssessmentId = assessmentId,
                    Code = code,
                    Title = model.Title,
                    QuestionCount = model.QuestionIds.Distinct().Count()
                });
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error creating assessment");
                return Bad("An error occurred while creating assessment", ResponseCode.ErrorOccured);
            }
        }
    }

    public async Task<BaseResponse> AssignAssessment(AssignAssessmentViewModel model, AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("RequestedBy", claims.UserId))
        {
            try
            {
                if (!Guid.TryParse(claims.UserId, out var userId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                if (model.TargetType != "Student" && model.TargetType != "Subject" && model.TargetType != "Classroom")
                    return Bad("TargetType must be Student, Subject, or Classroom");

                if (!model.TargetIds.Any())
                    return Bad("At least one target ID is required");

                var now = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");

                var assignments = model.TargetIds.Select(targetId => new Dictionary<string, object>
                {
                    { "Id", Guid.NewGuid() },
                    { "AssessmentId", model.AssessmentId },
                    { "TargetType", model.TargetType },
                    { "TargetId", targetId },
                    { "SchoolId", schoolId },
                    { "CreatedBy", userId },
                    { "CreationDate", now },
                    { "IsActive", true }
                }).ToList();

                using var scope = _dbTransactionScopeFactory.Create("DbConnectionString");
                try
                {
                    await _assignmentCommand.CreateBatchAsync(scope.Transaction, scope.Connection, assignments);
                    await scope.CommitAsync();
                }
                catch
                {
                    try { await scope.RollbackAsync(); } catch { }
                    throw;
                }

                // Disabled — fan-out-on-write was judged too much extra storage; the
                // dashboard will surface "what's new" instead. Implementation kept in
                // place (NotificationService et al.) in case this gets revisited.
                //_ = Task.Run(() => _notificationService.NotifyAssessmentAssignedAsync(
                //    model.AssessmentId, model.TargetType, model.TargetIds.ToList(), schoolId));

                return Ok($"Assessment assigned to {assignments.Count} {model.TargetType}(s)");
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error assigning assessment");
                return Bad("An error occurred while assigning assessment", ResponseCode.ErrorOccured);
            }
        }
    }

    public async Task<BaseResponse> GetStudentAssessments(AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("RequestedBy", claims.UserId))
        {
            try
            {
                if (!Guid.TryParse(claims.UserId, out var studentId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                var sql = "SELECT DISTINCT " +
                    "a.Id AS AssessmentId, " +
                    "a.Code, " +
                    "a.Title, " +
                    "a.Description, " +
                    "ac.TimeLimitMinutes, " +
                    "(SELECT COUNT(*) FROM AssessmentQuestion WHERE AssessmentId = a.Id AND IsActive = 1) AS QuestionCount, " +
                    "at2.AttemptNumber, " +
                    "at2.FinalScorePercent, " +
                    "at2.IsPassed, " +
                    "CASE WHEN at2.Id IS NULL THEN 'NotStarted' " +
                    "     WHEN at2.Status = 'InProgress' THEN 'InProgress' " +
                    "     ELSE 'Completed' END AS Status " +
                    "FROM Assessments a " +
                    "JOIN AssessmentConfig ac ON ac.AssessmentId = a.Id AND ac.IsActive = 1 " +
                    "JOIN AssessmentAssignment aa ON aa.AssessmentId = a.Id AND aa.IsActive = 1 " +
                    "LEFT JOIN ( " +
                    "    SELECT AssessmentId, AttemptNumber, FinalScorePercent, IsPassed, Status, Id, " +
                    "           ROW_NUMBER() OVER (PARTITION BY AssessmentId ORDER BY AttemptNumber DESC) AS rn " +
                    "    FROM AssessmentAttempt " +
                    "    WHERE StudentId = @StudentId AND SchoolId = @SchoolId " +
                    ") at2 ON at2.AssessmentId = a.Id AND at2.rn = 1 " +
                    "WHERE a.SchoolId = @SchoolId " +
                    "AND ( " +
                    "    aa.TargetType = 'Student' AND aa.TargetId = @StudentId " +
                    "    OR aa.TargetType = 'Subject' AND aa.TargetId IN ( " +
                    "        SELECT cs.SubjectId " +
                    "        FROM StudentClassroom sc " +
                    "        JOIN ClassroomSubject cs ON cs.ClassroomId = sc.ClassroomId " +
                    "        WHERE sc.StudentId = @StudentId AND sc.IsActive = 1 AND cs.IsActive = 1 " +
                    "        UNION " +
                    "        SELECT sms.SubjectId " +
                    "        FROM StudentMinorSubject sms " +
                    "        WHERE sms.StudentId = @StudentId AND sms.IsActive = 1 " +
                    "    ) " +
                    "    OR aa.TargetType = 'Classroom' AND aa.TargetId IN ( " +
                    "        SELECT ClassroomId FROM StudentClassroom WHERE StudentId = @StudentId AND IsActive = 1 " +
                    "    ) " +
                    ") " +
                    "ORDER BY a.Title ASC";

                var parameters = new Dictionary<string, object>
                {
                    { "StudentId", studentId },
                    { "SchoolId", schoolId }
                };

                var rows = await _assessmentQuery.QueryAsync<AssessmentListItemDto>(sql, parameters);

                return Ok($"{rows.Count()} assessment(s) found", rows.ToList());
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error fetching student assessments");
                return Bad("An error occurred while fetching assessments", ResponseCode.ErrorOccured);
            }
        }
    }

    public async Task<BaseResponse> GetStudentAssessmentScores(AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("RequestedBy", claims.UserId))
        {
            try
            {
                if (!Guid.TryParse(claims.UserId, out var studentId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                if (!Enum.TryParse<UserRole>(claims.Role, ignoreCase: true, out var role)
                    || role != UserRole.Student)
                    return Bad("Only students can view assessment scores", ResponseCode.Forbidden);

                var sql = "SELECT DISTINCT " +
                    "a.Id AS AssessmentId, " +
                    "a.Code, " +
                    "a.Title, " +
                    "a.Description, " +
                    "ac.TimeLimitMinutes, " +
                    "(SELECT COUNT(*) FROM AssessmentQuestion WHERE AssessmentId = a.Id AND IsActive = 1) AS QuestionCount, " +
                    "ISNULL((SELECT SUM(ISNULL(MarksAllocation, 0)) " +
                    "    FROM AssessmentQuestion aq " +
                    "    JOIN Questions q ON q.Id = aq.QuestionId " +
                    "    WHERE aq.AssessmentId = a.Id AND aq.IsActive = 1), 0) AS TotalMarks, " +
                    "at2.Id AS AttemptId, " +
                    "at2.AttemptNumber, " +
                    "at2.IsOfficial, " +
                    "at2.FinalScorePercent, " +
                    "at2.AutoMarksObtained, " +
                    "at2.ManualMarksObtained, " +
                    "at2.IsPassed, " +
                    "at2.TimeTakenSeconds, " +
                    "at2.StartedAt, " +
                    "at2.SubmittedAt, " +
                    "CASE WHEN at2.Id IS NULL THEN 'NotStarted' " +
                    "     WHEN at2.Status = 'InProgress' THEN 'InProgress' " +
                    "     ELSE at2.Status END AS Status " +
                    "FROM Assessments a " +
                    "JOIN AssessmentConfig ac ON ac.AssessmentId = a.Id AND ac.IsActive = 1 " +
                    "JOIN AssessmentAssignment aa ON aa.AssessmentId = a.Id AND aa.IsActive = 1 " +
                    "LEFT JOIN ( " +
                    "    SELECT Id, AssessmentId, AttemptNumber, IsOfficial, " +
                    "           FinalScorePercent, AutoMarksObtained, ManualMarksObtained, " +
                    "           IsPassed, Status, TimeTakenSeconds, StartedAt, SubmittedAt, " +
                    "           ROW_NUMBER() OVER (PARTITION BY AssessmentId ORDER BY AttemptNumber DESC) AS rn " +
                    "    FROM AssessmentAttempt " +
                    "    WHERE StudentId = @StudentId AND SchoolId = @SchoolId " +
                    ") at2 ON at2.AssessmentId = a.Id AND at2.rn = 1 " +
                    "WHERE a.SchoolId = @SchoolId AND a.IsActive = 1 " +
                    "AND ( " +
                    "    aa.TargetType = 'Student' AND aa.TargetId = @StudentId " +
                    "    OR aa.TargetType = 'Subject' AND aa.TargetId IN ( " +
                    "        SELECT cs.SubjectId " +
                    "        FROM StudentClassroom sc " +
                    "        JOIN ClassroomSubject cs ON cs.ClassroomId = sc.ClassroomId " +
                    "        WHERE sc.StudentId = @StudentId AND sc.IsActive = 1 AND cs.IsActive = 1 " +
                    "        UNION " +
                    "        SELECT sms.SubjectId " +
                    "        FROM StudentMinorSubject sms " +
                    "        WHERE sms.StudentId = @StudentId AND sms.IsActive = 1 " +
                    "    ) " +
                    "    OR aa.TargetType = 'Classroom' AND aa.TargetId IN ( " +
                    "        SELECT ClassroomId FROM StudentClassroom WHERE StudentId = @StudentId AND IsActive = 1 " +
                    "    ) " +
                    ") " +
                    "ORDER BY a.Title ASC";

                using var conn = new SqlConnection(_connString);
                var rows = await conn.QueryAsync<StudentAssessmentScoreDto>(
                    sql, new { StudentId = studentId, SchoolId = schoolId });

                return Ok($"{rows.Count()} assessment score(s) found", rows.ToList());
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error fetching student assessment scores");
                return Bad("An error occurred while fetching assessment scores", ResponseCode.ErrorOccured);
            }
        }
    }

    public async Task<BaseResponse> GetAssessmentDetailByCode(string code, AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("RequestedBy", claims.UserId))
        {
            try
            {
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                if (string.IsNullOrWhiteSpace(code))
                    return Bad("Assessment code is required");

                var assessmentSql = "SELECT TOP 1 a.Id, a.Code, a.Title, a.Description, " +
                    "ac.TimeLimitMinutes, ac.PassMarkPercent, ac.ShuffleQuestions, ac.ShowResultImmediately, " +
                    "ac.ShowCorrectAnswers, ac.ExpiresAt " +
                    "FROM Assessments a " +
                    "JOIN AssessmentConfig ac ON ac.AssessmentId = a.Id AND ac.IsActive = 1 " +
                    "WHERE a.Code = @Code AND a.SchoolId = @SchoolId";

                var assessmentParams = new Dictionary<string, object>
                {
                    { "Code", code.Trim() },
                    { "SchoolId", schoolId }
                };

                var assessment = await _assessmentQuery.SelectByColumns(assessmentSql, assessmentParams);
                if (assessment is null)
                    return Bad("Assessment not found", ResponseCode.NotFound);

                using var conn = new SqlConnection(_connString);
                conn.Open();

                var questionSql = "SELECT q.Id AS QuestionId, q.Title, q.TextContent, q.QuestionType, " +
                    "q.DifficultyLevel, q.MarksAllocation, aq.DisplayOrder " +
                    "FROM AssessmentQuestion aq " +
                    "JOIN Questions q ON q.Id = aq.QuestionId " +
                    "WHERE aq.AssessmentId = @AssessmentId " +
                    "AND aq.SchoolId = @SchoolId " +
                    "AND aq.IsActive = 1 " +
                    "ORDER BY aq.DisplayOrder ASC";

                var questionRows = await conn.QueryAsync<AssessmentQuestionDto>(
                    questionSql, new { AssessmentId = assessment.Id, SchoolId = schoolId });

                var questionList = questionRows.ToList();

                if (questionList.Any())
                {
                    var qIds = questionList.Select(q => q.QuestionId).ToList();
                    var optionSql = "SELECT QuestionId, Id AS OptionId, OptionLabel, OptionText " +
                        "FROM QuestionOptions " +
                        "WHERE QuestionId IN @QuestionIds";

                    var options = await conn.QueryAsync<AssessmentOptionDto>(
                        optionSql, new { QuestionIds = qIds });

                    var optionsLookup = options.GroupBy(o => o.QuestionId)
                        .ToDictionary(g => g.Key, g => g.ToList());

                    foreach (var q in questionList)
                    {
                        if (optionsLookup.TryGetValue(q.QuestionId, out var opts))
                            q.Options = opts;
                    }
                }

                var configSql = "SELECT TOP 1 * FROM AssessmentConfig WHERE AssessmentId = @AssessmentId AND IsActive = 1";
                var config = await _configQuery.SelectByColumns(configSql, new Dictionary<string, object> { { "AssessmentId", assessment.Id } });

                var dto = new AssessmentDetailDto
                {
                    AssessmentId = assessment.Id,
                    Code = assessment.Code,
                    Title = assessment.Title,
                    Description = assessment.Description,
                    TimeLimitMinutes = config?.TimeLimitMinutes ?? 0,
                    PassMarkPercent = config?.PassMarkPercent ?? 50,
                    ShuffleQuestions = config?.ShuffleQuestions ?? false,
                    ShowResultImmediately = config?.ShowResultImmediately ?? true,
                    ShowCorrectAnswers = config?.ShowCorrectAnswers ?? false,
                    ExpiresAt = config?.ExpiresAt,
                    QuestionCount = questionList.Count,
                    TotalMarks = (int)questionList.Sum(q => q.MarksAllocation),
                    Questions = questionList
                };

                return Ok("Assessment detail retrieved", dto);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error fetching assessment detail by code - Code: {Code}", code);
                return Bad("An error occurred while fetching assessment detail", ResponseCode.ErrorOccured);
            }
        }
    }

    public async Task<BaseResponse> GetAssessmentDetail(Guid assessmentId, AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("RequestedBy", claims.UserId))
        {
            try
            {
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                var assessmentSql = "SELECT TOP 1 a.Id, a.Code, a.Title, a.Description, " +
                    "ac.TimeLimitMinutes, ac.PassMarkPercent, ac.ShuffleQuestions, ac.ShowResultImmediately, " +
                    "ac.ShowCorrectAnswers, ac.ExpiresAt " +
                    "FROM Assessments a " +
                    "JOIN AssessmentConfig ac ON ac.AssessmentId = a.Id AND ac.IsActive = 1 " +
                    "WHERE a.Id = @AssessmentId AND a.SchoolId = @SchoolId";

                var assessmentParams = new Dictionary<string, object>
                {
                    { "AssessmentId", assessmentId },
                    { "SchoolId", schoolId }
                };

                var assessment = await _assessmentQuery.SelectByColumns(assessmentSql, assessmentParams);
                if (assessment is null)
                    return Bad("Assessment not found", ResponseCode.NotFound);

                using var conn = new SqlConnection(_connString);
                conn.Open();

                var questionSql = "SELECT q.Id AS QuestionId, q.Title, q.TextContent, q.QuestionType, " +
                    "q.DifficultyLevel, q.MarksAllocation, aq.DisplayOrder, " +
                    "q.ImageUrl, q.SnapshotUrl, q.BoardSessionId, q.HasBoardSession, q.HasMedia, q.HasAudio " +
                    "FROM AssessmentQuestion aq " +
                    "JOIN Questions q ON q.Id = aq.QuestionId " +
                    "WHERE aq.AssessmentId = @AssessmentId " +
                    "AND aq.SchoolId = @SchoolId " +
                    "AND aq.IsActive = 1 " +
                    "ORDER BY aq.DisplayOrder ASC";

                var questionRows = await conn.QueryAsync<AssessmentQuestionDto>(
                    questionSql, new { AssessmentId = assessmentId, SchoolId = schoolId });

                var questionList = questionRows.ToList();

                // Fetch options for objective questions
                if (questionList.Any())
                {
                    var qIds = questionList.Select(q => q.QuestionId).ToList();
                    var optionSql = "SELECT QuestionId, Id AS OptionId, OptionLabel, OptionText " +
                        "FROM QuestionOptions " +
                        "WHERE QuestionId IN @QuestionIds";

                    var options = await conn.QueryAsync<AssessmentOptionDto>(
                        optionSql, new { QuestionIds = qIds });

                    var optionsLookup = options.GroupBy(o => o.QuestionId)
                        .ToDictionary(g => g.Key, g => g.ToList());

                    foreach (var q in questionList)
                    {
                        if (optionsLookup.TryGetValue(q.QuestionId, out var opts))
                            q.Options = opts;
                    }
                }

                var configSql = "SELECT TOP 1 * FROM AssessmentConfig WHERE AssessmentId = @AssessmentId AND IsActive = 1";
                var config = await _configQuery.SelectByColumns(configSql, new Dictionary<string, object> { { "AssessmentId", assessmentId } });

                foreach (var q in questionList)
                {
                    q.MarksAllocation = ResolveDifficultyMarks(config, q.DifficultyLevel, q.MarksAllocation);
                }

                var dto = new AssessmentDetailDto
                {
                    AssessmentId = assessment.Id,
                    Code = assessment.Code,
                    Title = assessment.Title,
                    Description = assessment.Description,
                    TimeLimitMinutes = config?.TimeLimitMinutes ?? 0,
                    PassMarkPercent = config?.PassMarkPercent ?? 50,
                    ShuffleQuestions = config?.ShuffleQuestions ?? false,
                    ShowResultImmediately = config?.ShowResultImmediately ?? true,
                    ShowCorrectAnswers = config?.ShowCorrectAnswers ?? false,
                    ExpiresAt = config?.ExpiresAt,
                    QuestionCount = questionList.Count,
                    TotalMarks = (int)questionList.Sum(q => q.MarksAllocation),
                    Questions = questionList
                };

                return Ok("Assessment detail retrieved", dto);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error fetching assessment detail");
                return Bad("An error occurred while fetching assessment detail", ResponseCode.ErrorOccured);
            }
        }
    }

    public async Task<BaseResponse> StartAttempt(Guid assessmentId, AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("RequestedBy", claims.UserId))
        {
            try
            {
                if (!Guid.TryParse(claims.UserId, out var studentId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                var now = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");

                // Check if there is already an InProgress attempt
                var inProgressSql = "SELECT TOP 1 Id FROM AssessmentAttempt " +
                    "WHERE AssessmentId = @AssessmentId " +
                    "AND StudentId = @StudentId " +
                    "AND SchoolId = @SchoolId " +
                    "AND Status = 'InProgress'";

                var inProgress = await _attemptQuery.SelectByColumns(inProgressSql, new Dictionary<string, object>
                {
                    { "AssessmentId", assessmentId },
                    { "StudentId", studentId },
                    { "SchoolId", schoolId }
                });

                if (inProgress is not null)
                    return Ok("You have an active attempt. Resume it.", new { AttemptId = inProgress.Id, Resume = true });

                // Count existing attempts
                var countSql = "SELECT COUNT(*) FROM AssessmentAttempt " +
                    "WHERE AssessmentId = @AssessmentId " +
                    "AND StudentId = @StudentId " +
                    "AND SchoolId = @SchoolId " +
                    "AND Status IN ('Submitted','PartiallyGraded','FullyGraded')";

                var countResult = await _attemptQuery.QueryAsync<int>(countSql, new Dictionary<string, object>
                {
                    { "AssessmentId", assessmentId },
                    { "StudentId", studentId },
                    { "SchoolId", schoolId }
                });

                int existingAttempts = countResult.FirstOrDefault();
                int attemptNumber = existingAttempts + 1;
                bool isOfficial = existingAttempts == 0;

                // Verify assessment exists and get config
                var configSql = "SELECT TOP 1 * FROM AssessmentConfig " +
                    "WHERE AssessmentId = @AssessmentId AND IsActive = 1";

                var config = await _configQuery.SelectByColumns(configSql, new Dictionary<string, object>
                {
                    { "AssessmentId", assessmentId }
                });

                if (config is null)
                    return Bad("Assessment configuration not found", ResponseCode.NotFound);

                if (config.ExpiresAt.HasValue && DateTime.UtcNow > config.ExpiresAt.Value)
                    return Bad("Assessment has expired", ResponseCode.BadRequest);

                // Create attempt
                var attemptId = Guid.NewGuid();
                var attemptDict = new Dictionary<string, object>
                {
                    { "Id", attemptId },
                    { "AssessmentId", assessmentId },
                    { "StudentId", studentId },
                    { "SchoolId", schoolId },
                    { "AttemptNumber", attemptNumber },
                    { "IsOfficial", isOfficial },
                    { "AutoMarksObtained", 0m },
                    { "ManualMarksObtained", 0m },
                    { "TotalMarks", 0m },
                    { "Status", "InProgress" },
                    { "StartedAt", now },
                    { "CreationDate", now },
                    { "ModifiedDate", now }
                };
                (await _periods.ResolveNowAsync(schoolId)).ApplyTo(attemptDict);
                await _attemptCommand.Create(attemptDict);

                // Fetch questions
                using var conn = new SqlConnection(_connString);
                conn.Open();

                var shuffle = config.ShuffleQuestions;

                var questionSql = "SELECT q.Id AS QuestionId, q.Title, q.TextContent, q.QuestionType, " +
                    "q.DifficultyLevel, q.MarksAllocation, aq.DisplayOrder, " +
                    "q.ImageUrl, q.SnapshotUrl, q.BoardSessionId, q.HasBoardSession, q.HasMedia, q.HasAudio " +
                    "FROM AssessmentQuestion aq " +
                    "JOIN Questions q ON q.Id = aq.QuestionId " +
                    "WHERE aq.AssessmentId = @AssessmentId " +
                    "AND aq.SchoolId = @SchoolId " +
                    "AND aq.IsActive = 1 " +
                    "ORDER BY aq.DisplayOrder ASC";

                var questions = (await conn.QueryAsync<AssessmentQuestionDto>(
                    questionSql, new { AssessmentId = assessmentId, SchoolId = schoolId })).ToList();

                if (shuffle)
                {
                    var rng = new Random();
                    questions = questions.OrderBy(_ => rng.Next()).ToList();
                }

                // Resolve marks per question using assessment config difficulty levels
                foreach (var q in questions)
                {
                    q.MarksAllocation = ResolveDifficultyMarks(config, q.DifficultyLevel, q.MarksAllocation);
                }

                // Fetch options
                if (questions.Any())
                {
                    var qIds = questions.Select(q => q.QuestionId).ToList();
                    var optionSql = "SELECT QuestionId, Id AS OptionId, OptionLabel, OptionText " +
                        "FROM QuestionOptions " +
                        "WHERE QuestionId IN @QuestionIds";

                    var options = await conn.QueryAsync<AssessmentOptionDto>(
                        optionSql, new { QuestionIds = qIds });

                    var optionsLookup = options.GroupBy(o => o.QuestionId)
                        .ToDictionary(g => g.Key, g => g.ToList());

                    foreach (var q in questions)
                    {
                        if (optionsLookup.TryGetValue(q.QuestionId, out var opts))
                            q.Options = opts;
                    }
                }

                return Ok("Attempt started", new
                {
                    AttemptId = attemptId,
                    AttemptNumber = attemptNumber,
                    IsOfficial = isOfficial,
                    TimeLimitMinutes = config.TimeLimitMinutes,
                    Questions = questions
                });
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error starting assessment attempt");
                return Bad("An error occurred while starting attempt", ResponseCode.ErrorOccured);
            }
        }
    }

    public async Task<BaseResponse> SubmitAllAnswers(SubmitAssessmentBatchViewModel model, AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("RequestedBy", claims.UserId))
        {
            try
            {
                if (model.Answers == null || model.Answers.Count == 0)
                    return Bad("No answers provided");

                var grouped = model.Answers.GroupBy(a => a.AttemptId).ToList();
                if (grouped.Count != 1)
                    return Bad("All answers must belong to the same attempt");

                var attemptId = grouped[0].Key;

                if (!Guid.TryParse(claims.UserId, out var studentId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                var now = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");

                var attemptSql = "SELECT TOP 1 Id, StartedAt FROM AssessmentAttempt " +
                    "WHERE Id = @Id " +
                    "AND StudentId = @StudentId " +
                    "AND SchoolId = @SchoolId " +
                    "AND Status = 'InProgress'";

                var attempt = await _attemptQuery.SelectByColumns(attemptSql, new Dictionary<string, object>
                {
                    { "Id", attemptId },
                    { "StudentId", studentId },
                    { "SchoolId", schoolId }
                });

                if (attempt is null)
                    return Bad("Attempt not found or already submitted", ResponseCode.NotFound);

                using var scope = _dbTransactionScopeFactory.Create("DbConnectionString");

                foreach (var answer in model.Answers)
                {
                    var existingSql = "SELECT TOP 1 Id FROM AssessmentAttemptAnswer " +
                        "WHERE AttemptId = @AttemptId AND QuestionId = @QuestionId";

                    var existing = await scope.Connection.QueryFirstOrDefaultAsync(existingSql,
                        new { AttemptId = attemptId, QuestionId = answer.QuestionId },
                        transaction: scope.Transaction);

                    if (existing is not null)
                        continue;

                    var questionInfo = await scope.Connection.QueryFirstOrDefaultAsync(
                        "SELECT QuestionType, DifficultyLevel, MarksAllocation FROM Questions WHERE Id = @QuestionId",
                        new { QuestionId = answer.QuestionId },
                        transaction: scope.Transaction);

                    var questionType = (int)(questionInfo?.QuestionType ?? 0);
                    var difficultyLevel = (int)(questionInfo?.DifficultyLevel ?? 0);
                    var questionMarks = (decimal)(questionInfo?.MarksAllocation ?? 0);

                    var assessmentConfig = await _configQuery.SelectByColumns(
                        "SELECT TOP 1 * FROM AssessmentConfig WHERE AssessmentId = (SELECT AssessmentId FROM AssessmentAttempt WHERE Id = @AttemptId) AND IsActive = 1",
                        new Dictionary<string, object> { { "@AttemptId", attemptId } });

                    var resolvedMaxMarks = ResolveDifficultyMarks(assessmentConfig, difficultyLevel, questionMarks);

                    decimal autoMarks = 0;
                    bool? isCorrect = null;

                    if (answer.SelectedOptionId.HasValue)
                    {
                        var correctOption = await scope.Connection.QueryFirstOrDefaultAsync<Guid?>(
                            "SELECT Id FROM QuestionOptions WHERE QuestionId = @QuestionId AND IsCorrect = 1",
                            new { QuestionId = answer.QuestionId },
                            transaction: scope.Transaction);

                        isCorrect = answer.SelectedOptionId == correctOption;
                        if (isCorrect == true)
                            autoMarks = resolvedMaxMarks;
                    }

                    var answerId = Guid.NewGuid();
                    await _answerCommand.Create(scope.Transaction, scope.Connection, new Dictionary<string, object>
                    {
                        { "Id", answerId },
                        { "AttemptId", attemptId },
                        { "QuestionId", answer.QuestionId },
                        { "SchoolId", schoolId },
                        { "QuestionType", questionType },
                        { "SelectedOptionId", answer.SelectedOptionId ?? (object)DBNull.Value },
                        { "IsCorrect", (object?)isCorrect ?? DBNull.Value },
                        { "AutoMarksObtained", autoMarks > 0 ? autoMarks : 0 },
                        { "TypedAnswer", answer.TypedAnswer ?? (object)DBNull.Value },
                        { "BoardSessionId", answer.BoardSessionId ?? (object)DBNull.Value },
                        { "AudioUrl", answer.AudioUrl ?? (object)DBNull.Value },
                        { "MaxMarks", resolvedMaxMarks },
                        { "IsSkipped", answer.IsSkipped },
                        { "CreationDate", now },
                        { "ModifiedDate", now }
                    });
                }

                var scoreSql = "SELECT " +
                    "ISNULL(SUM(AutoMarksObtained), 0) + ISNULL(SUM(ManualMarksObtained), 0) AS Obtained, " +
                    "ISNULL(SUM(MaxMarks), 0) AS Total " +
                    "FROM AssessmentAttemptAnswer " +
                    "WHERE AttemptId = @AttemptId AND IsSkipped = 0";

                var scores = await scope.Connection.QueryFirstOrDefaultAsync(scoreSql,
                    new { AttemptId = attemptId },
                    transaction: scope.Transaction);

                decimal obtained = (decimal)(scores?.Obtained ?? 0);
                decimal total = (decimal)(scores?.Total ?? 0);

                var configSql = "SELECT TOP 1 ac.PassMarkPercent, ac.ShowResultImmediately, ac.ShowCorrectAnswers " +
                    "FROM AssessmentConfig ac " +
                    "JOIN AssessmentAttempt at2 ON at2.AssessmentId = ac.AssessmentId " +
                    "WHERE at2.Id = @AttemptId AND ac.IsActive = 1";

                var config = await _configQuery.SelectByColumns(configSql,
                    new Dictionary<string, object> { { "AttemptId", attemptId } });

                int passMark = config?.PassMarkPercent ?? 50;
                bool showResult = config?.ShowResultImmediately ?? true;
                bool showCorrectAnswers = config?.ShowCorrectAnswers ?? false;

                decimal finalScore = total > 0
                    ? Math.Round((obtained / total) * 100, 2)
                    : 0m;

                bool isPassed = finalScore >= passMark;

                int timeTaken = 0;
                if (DateTime.TryParse(attempt.StartedAt, out var started))
                {
                    timeTaken = (int)(DateTime.UtcNow - started).TotalSeconds;
                }

                await _attemptCommand.UpdateTableColumnById(
                    new Dictionary<string, object>
                    {
                        { "AutoMarksObtained", obtained },
                        { "TotalMarks", total },
                        { "FinalScorePercent", finalScore },
                        { "IsPassed", isPassed },
                        { "Status", "Submitted" },
                        { "SubmittedAt", now },
                        { "TimeTakenSeconds", timeTaken },
                        { "ModifiedDate", now }
                    },
                    new KeyValuePair<string, object>("Id", attemptId));

                await scope.CommitAsync();

                if (showResult)
                {
                    var answers = new List<AssessmentAnswerResultDto>();
                    if (showCorrectAnswers)
                    {
                        var answerSql = "SELECT QuestionId, QuestionType, MaxMarks, " +
                            "ISNULL(AutoMarksObtained, 0) + ISNULL(ManualMarksObtained, 0) AS MarksObtained, " +
                            "IsCorrect, TypedAnswer, TeacherFeedback, IsSkipped " +
                            "FROM AssessmentAttemptAnswer " +
                            "WHERE AttemptId = @AttemptId " +
                            "ORDER BY CreationDate ASC";

                        var answerRows = await scope.Connection.QueryAsync<AssessmentAnswerResultDto>(
                            answerSql, new { AttemptId = attemptId },
                            transaction: scope.Transaction);
                        answers = answerRows.ToList();
                    }

                    return Ok("Assessment submitted", new AssessmentResultDto
                    {
                        AttemptId = attempt.Id,
                        AssessmentCode = "",
                        Title = "",
                        AttemptNumber = 0,
                        IsOfficial = false,
                        TotalMarks = total,
                        AutoMarksObtained = obtained,
                        ManualMarksObtained = 0,
                        FinalScorePercent = finalScore,
                        IsPassed = isPassed,
                        Status = "Submitted",
                        SubmittedAt = now,
                        Answers = answers
                    });
                }

                return Ok("Assessment submitted successfully");
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error submitting all answers");
                return Bad("An error occurred while submitting answers", ResponseCode.ErrorOccured);
            }
        }
    }

    public async Task<BaseResponse> SubmitAnswer(SubmitAssessmentAnswerViewModel model, AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("RequestedBy", claims.UserId))
        {
            try
            {
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);
                if (!Guid.TryParse(claims.UserId, out var studentId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                var now = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");

                var attemptSql = "SELECT TOP 1 Id, TotalMarks FROM AssessmentAttempt " +
                    "WHERE Id = @Id " +
                    "AND StudentId = @StudentId " +
                    "AND SchoolId = @SchoolId " +
                    "AND Status = 'InProgress'";

                var attempt = await _attemptQuery.SelectByColumns(attemptSql, new Dictionary<string, object>
                {
                    { "Id", model.AttemptId },
                    { "StudentId", studentId },
                    { "SchoolId", schoolId }
                });

                if (attempt is null)
                    return Bad("Attempt not found or already submitted", ResponseCode.NotFound);

                using var conn = new SqlConnection(_connString);
                conn.Open();

                // Resolve question info from Questions table
                var questionInfo = await conn.QueryFirstOrDefaultAsync(
                    "SELECT QuestionType, DifficultyLevel, MarksAllocation FROM Questions WHERE Id = @QuestionId",
                    new { QuestionId = model.QuestionId });

                var questionType = (int)(questionInfo?.QuestionType ?? 0);
                var difficultyLevel = (int)(questionInfo?.DifficultyLevel ?? 0);
                var questionMarks = (decimal)(questionInfo?.MarksAllocation ?? 0);

                var assessmentConfig = await _configQuery.SelectByColumns(
                    "SELECT TOP 1 * FROM AssessmentConfig WHERE AssessmentId = (SELECT AssessmentId FROM AssessmentAttempt WHERE Id = @AttemptId) AND IsActive = 1",
                    new Dictionary<string, object> { { "@AttemptId", model.AttemptId } });

                var resolvedMaxMarks = ResolveDifficultyMarks(assessmentConfig, difficultyLevel, questionMarks);

                // Auto-grade for objective questions
                decimal autoMarks = 0;
                bool? isCorrect = null;

                if (model.SelectedOptionId.HasValue)
                {
                    var correctOption = await conn.QueryFirstOrDefaultAsync<Guid?>(
                        "SELECT Id FROM QuestionOptions WHERE QuestionId = @QuestionId AND IsCorrect = 1",
                        new { QuestionId = model.QuestionId });

                    isCorrect = model.SelectedOptionId == correctOption;

                    if (isCorrect == true)
                        autoMarks = resolvedMaxMarks;
                }

                // Upsert answer
                var existingSql = "SELECT TOP 1 Id FROM AssessmentAttemptAnswer " +
                    "WHERE AttemptId = @AttemptId AND QuestionId = @QuestionId";

                var existing = await _answerQuery.SelectByColumns(existingSql, new Dictionary<string, object>
                {
                    { "AttemptId", model.AttemptId },
                    { "QuestionId", model.QuestionId }
                });

                if (existing is null)
                {
                    var answerId = Guid.NewGuid();
                    await _answerCommand.Create(new Dictionary<string, object>
                    {
                        { "Id", answerId },
                        { "AttemptId", model.AttemptId },
                        { "QuestionId", model.QuestionId },
                        { "SchoolId", schoolId },
                        { "QuestionType", questionType },
                        { "SelectedOptionId", model.SelectedOptionId },
                        { "IsCorrect", isCorrect },
                        { "AutoMarksObtained", autoMarks > 0 ? autoMarks : 0 },
                        { "TypedAnswer", model.TypedAnswer },
                        { "BoardSessionId", model.BoardSessionId},
                        { "AudioUrl", model.AudioUrl },
                        { "MaxMarks", resolvedMaxMarks },
                        { "IsSkipped", model.IsSkipped },
                        { "CreationDate", now },
                        { "ModifiedDate", now }
                    });

                    // // Save multiple board session references (essay / short-answer)
                    // var boardsToSave = new List<AnswerBoardInput>();
                    // if (!string.IsNullOrWhiteSpace(model.BoardSessionId))
                    //     boardsToSave.Add(new AnswerBoardInput { BoardSessionId = model.BoardSessionId });
                    // if (model.Boards?.Any() == true)
                    //     boardsToSave.AddRange(model.Boards.Where(b => !string.IsNullOrWhiteSpace(b.BoardSessionId)));

                    // if (boardsToSave.Any())
                    // {
                    //     foreach (var b in boardsToSave)
                    //     {
                    //         await _answerBoardCommand.Create(new Dictionary<string, object>
                    //         {
                    //             { "Id", Guid.NewGuid() },
                    //             { "AnswerId", answerId },
                    //             { "BoardSessionId", b.BoardSessionId.Trim() },
                    //             { "BoardIndex", (object?)b.BoardIndex ?? DBNull.Value },
                    //             { "BoardLabel", (object?)b.BoardLabel ?? DBNull.Value },
                    //             { "CreatedAt", now }
                    //         });
                    //     }
                    // }
                }

                return Ok("Answer saved");
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error submitting answer");
                return Bad("An error occurred while submitting answer", ResponseCode.ErrorOccured);
            }
        }
    }

    public async Task<BaseResponse> SubmitAttempt(Guid attemptId, AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("RequestedBy", claims.UserId))
        {
            try
            {
                if (!Guid.TryParse(claims.UserId, out var studentId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                var now = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");

                var attemptSql = "SELECT TOP 1 Id, StartedAt FROM AssessmentAttempt " +
                    "WHERE Id = @AttemptId " +
                    "AND StudentId = @StudentId " +
                    "AND SchoolId = @SchoolId " +
                    "AND Status = 'InProgress'";

                var attempt = await _attemptQuery.SelectByColumns(attemptSql, new Dictionary<string, object>
                {
                    { "AttemptId", attemptId },
                    { "StudentId", studentId },
                    { "SchoolId", schoolId }
                });

                if (attempt is null)
                    return Bad("Attempt not found or already submitted", ResponseCode.NotFound);

                using var conn = new SqlConnection(_connString);
                conn.Open();

                // Calculate scores
                var scoreSql = "SELECT " +
                    "ISNULL(SUM(AutoMarksObtained), 0) + ISNULL(SUM(ManualMarksObtained), 0) AS Obtained, " +
                    "ISNULL(SUM(MaxMarks), 0) AS Total " +
                    "FROM AssessmentAttemptAnswer " +
                    "WHERE AttemptId = @AttemptId AND IsSkipped = 0";

                var scores = await conn.QueryFirstOrDefaultAsync(scoreSql, new { AttemptId = attemptId });

                decimal obtained = (decimal)(scores?.Obtained ?? 0);
                decimal total = (decimal)(scores?.Total ?? 0);

                // Get pass mark
                var configSql = "SELECT TOP 1 ac.PassMarkPercent, ac.ShowResultImmediately, ac.ShowCorrectAnswers " +
                    "FROM AssessmentConfig ac " +
                    "JOIN AssessmentAttempt at2 ON at2.AssessmentId = ac.AssessmentId " +
                    "WHERE at2.Id = @AttemptId AND ac.IsActive = 1";

                var config = await _configQuery.SelectByColumns(configSql, new Dictionary<string, object>
                {
                    { "AttemptId", attemptId }
                });

                int passMark = config?.PassMarkPercent ?? 50;
                bool showResult = config?.ShowResultImmediately ?? true;
                bool showCorrectAnswers = config?.ShowCorrectAnswers ?? false;

                decimal finalScore = total > 0
                    ? Math.Round((obtained / total) * 100, 2)
                    : 0m;

                bool isPassed = finalScore >= passMark;

                // Calculate time taken
                int timeTaken = 0;
                if (DateTime.TryParse(attempt.StartedAt, out var started))
                {
                    timeTaken = (int)(DateTime.UtcNow - started).TotalSeconds;
                }

                await _attemptCommand.UpdateTableColumnById(
                    new Dictionary<string, object>
                    {
                        { "AutoMarksObtained", obtained },
                        { "TotalMarks", total },
                        { "FinalScorePercent", finalScore },
                        { "IsPassed", isPassed },
                        { "Status", "Submitted" },
                        { "SubmittedAt", now },
                        { "TimeTakenSeconds", timeTaken },
                        { "ModifiedDate", now }
                    },
                    new KeyValuePair<string, object>("Id", attemptId));

                if (showResult)
                {
                    var answers = new List<AssessmentAnswerResultDto>();
                    if (showCorrectAnswers)
                    {
                        var answerSql = "SELECT QuestionId, QuestionType, MaxMarks, " +
                            "ISNULL(AutoMarksObtained, 0) + ISNULL(ManualMarksObtained, 0) AS MarksObtained, " +
                            "IsCorrect, TypedAnswer, TeacherFeedback, IsSkipped " +
                            "FROM AssessmentAttemptAnswer " +
                            "WHERE AttemptId = @AttemptId " +
                            "ORDER BY CreationDate ASC";

                        var answerRows = await conn.QueryAsync<AssessmentAnswerResultDto>(
                            answerSql, new { AttemptId = attemptId });
                        answers = answerRows.ToList();
                    }

                    return Ok("Assessment submitted", new AssessmentResultDto
                    {
                        AttemptId = attempt.Id,
                        AssessmentCode = "",
                        Title = "",
                        AttemptNumber = 0,
                        IsOfficial = false,
                        TotalMarks = total,
                        AutoMarksObtained = obtained,
                        ManualMarksObtained = 0,
                        FinalScorePercent = finalScore,
                        IsPassed = isPassed,
                        Status = "Submitted",
                        SubmittedAt = now,
                        Answers = answers
                    });
                }

                return Ok("Assessment submitted successfully");
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error submitting assessment attempt");
                return Bad("An error occurred while submitting attempt", ResponseCode.ErrorOccured);
            }
        }
    }

    public async Task<BaseResponse> GetResult(Guid attemptId, AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("RequestedBy", claims.UserId))
        {
            try
            {
                if (!Guid.TryParse(claims.UserId, out var studentId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                using var conn = new SqlConnection(_connString);
                conn.Open();

                var attemptSql = "SELECT " +
                    "at2.Id, at2.AssessmentId, at2.AttemptNumber, at2.IsOfficial, at2.Status, " +
                    "at2.AutoMarksObtained, at2.ManualMarksObtained, at2.TotalMarks, " +
                    "at2.FinalScorePercent, at2.IsPassed, at2.SubmittedAt, " +
                    "a.Code AS AssessmentCode, a.Title " +
                    "FROM AssessmentAttempt at2 " +
                    "JOIN Assessments a ON a.Id = at2.AssessmentId " +
                    "WHERE at2.Id = @AttemptId " +
                    "AND at2.StudentId = @StudentId " +
                    "AND at2.SchoolId = @SchoolId";

                var attempt = await conn.QueryFirstOrDefaultAsync(
                    attemptSql, new { AttemptId = attemptId, StudentId = studentId, SchoolId = schoolId });

                if (attempt is null)
                    return Bad("Attempt not found", ResponseCode.NotFound);

                var configSql = "SELECT TOP 1 ShowCorrectAnswers FROM AssessmentConfig " +
                    "WHERE AssessmentId = @AssessmentId AND IsActive = 1";

                bool showCorrectAnswers = false;
                try
                {
                    var config = await _configQuery.SelectByColumns(configSql, new Dictionary<string, object>
                    {
                        { "AssessmentId", (Guid)attempt.AssessmentId }
                    });
                    showCorrectAnswers = config?.ShowCorrectAnswers ?? false;
                }
                catch { /* ignore config read failures */ }

                var answers = new List<AssessmentAnswerResultDto>();
                if (showCorrectAnswers)
                {
                    // Option text is only populated for MCQ/TrueFalse questions (the only
                    // types with rows in QuestionOptions) — other types resolve to null,
                    // which the frontend already handles via TypedAnswer.
                    var answerSql = @"
                        SELECT
                            aaa.QuestionId, aaa.QuestionType, aaa.MaxMarks,
                            ISNULL(aaa.AutoMarksObtained, 0) + ISNULL(aaa.ManualMarksObtained, 0) AS MarksObtained,
                            aaa.IsCorrect, aaa.TypedAnswer, aaa.TeacherFeedback, aaa.IsSkipped,
                            q.Title AS QuestionTitle, q.TextContent AS QuestionText,
                            so.OptionText AS SelectedOptionText, so.OptionLabel AS SelectedOptionLabel,
                            co.OptionText AS CorrectOptionText, co.OptionLabel AS CorrectOptionLabel
                        FROM AssessmentAttemptAnswer aaa
                        JOIN Questions q ON q.Id = aaa.QuestionId
                        LEFT JOIN QuestionOptions so ON so.Id = aaa.SelectedOptionId
                        OUTER APPLY (
                            SELECT TOP 1 OptionText, OptionLabel
                            FROM QuestionOptions
                            WHERE QuestionId = aaa.QuestionId AND IsCorrect = 1
                        ) co
                        WHERE aaa.AttemptId = @AttemptId
                        ORDER BY aaa.CreationDate ASC";

                    var answerRows = await conn.QueryAsync<AssessmentAnswerResultDto>(
                        answerSql, new { AttemptId = attemptId });
                    answers = answerRows.ToList();
                }

                // Rank among every student's OFFICIAL attempt at this assessment — not
                // the attempt being viewed here, which may itself be a non-official
                // retake. A student's position always reflects their official record.
                var rankSql = @"
                    SELECT StudentId,
                           RANK() OVER (ORDER BY FinalScorePercent DESC) AS Position,
                           COUNT(*) OVER () AS TotalStudents
                    FROM AssessmentAttempt
                    WHERE AssessmentId = @AssessmentId
                      AND SchoolId = @SchoolId
                      AND IsOfficial = 1
                      AND Status IN ('Submitted','PartiallyGraded','FullyGraded')
                      AND FinalScorePercent IS NOT NULL";

                var rankRows = (await conn.QueryAsync<AssessmentRankRow>(
                    rankSql, new { AssessmentId = (Guid)attempt.AssessmentId, SchoolId = schoolId })).ToList();

                var myRank = rankRows.FirstOrDefault(r => r.StudentId == studentId);

                return Ok("Result retrieved", new AssessmentResultDto
                {
                    AttemptId = attempt.Id,
                    AssessmentCode = attempt.AssessmentCode,
                    Title = attempt.Title,
                    AttemptNumber = attempt.AttemptNumber,
                    IsOfficial = attempt.IsOfficial,
                    TotalMarks = attempt.TotalMarks,
                    AutoMarksObtained = attempt.AutoMarksObtained,
                    ManualMarksObtained = attempt.ManualMarksObtained,
                    FinalScorePercent = attempt.FinalScorePercent,
                    IsPassed = attempt.IsPassed,
                    Status = attempt.Status,
                    SubmittedAt = attempt.SubmittedAt?.ToString(),
                    Position = myRank?.Position,
                    TotalStudents = rankRows.Count,
                    Answers = answers
                });
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error fetching assessment result");
                return Bad("An error occurred while fetching result", ResponseCode.ErrorOccured);
            }
        }
    }

    public async Task<BaseResponse> GetAssignedAssessments(AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("RequestedBy", claims.UserId))
        {
            try
            {
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                using var conn = new SqlConnection(_connString);
                conn.Open();

                var sql = "SELECT " +
                    "a.Id AS AssessmentId, a.Code, a.Title, a.Description, ac.ExpiresAt, " +
                    "aa.Id AS AssignmentId, aa.TargetType, aa.TargetId, aa.CreationDate AS AssignedAt " +
                    "FROM Assessments a " +
                    "JOIN AssessmentConfig ac ON ac.AssessmentId = a.Id AND ac.IsActive = 1 " +
                    "JOIN AssessmentAssignment aa ON aa.AssessmentId = a.Id AND aa.IsActive = 1 " +
                    "WHERE a.SchoolId = @SchoolId " +
                    "AND EXISTS (SELECT 1 FROM AssessmentAssignment WHERE AssessmentId = a.Id AND IsActive = 1) " +
                    "ORDER BY a.CreatedAt DESC, aa.TargetType";

                var rows = await conn.QueryAsync<dynamic>(sql, new { SchoolId = schoolId });

                var grouped = new List<AssignedAssessmentItemDto>();
                foreach (var row in rows)
                {
                    var existing = grouped.FirstOrDefault(g => g.AssessmentId == (Guid)row.AssessmentId);
                    if (existing == null)
                    {
                        existing = new AssignedAssessmentItemDto
                        {
                            AssessmentId = row.AssessmentId,
                            Code = row.Code,
                            Title = row.Title,
                            Description = row.Description,
                            ExpiresAt = row.ExpiresAt
                        };
                        grouped.Add(existing);
                    }

                    existing.Targets.Add(new AssignmentTargetDto
                    {
                        AssignmentId = row.AssignmentId,
                        TargetType = row.TargetType,
                        TargetId = row.TargetId,
                        AssignedAt = row.AssignedAt
                    });
                }

                return Ok($"{grouped.Count} assessment(s) with assignments found", grouped);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error fetching assigned assessments");
                return Bad("An error occurred while fetching assigned assessments", ResponseCode.ErrorOccured);
            }
        }
    }

    public async Task<BaseResponse> GetClassroomAssessmentPerformance(Guid classroomId, AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("ClassroomId", classroomId))
        {
            try
            {
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                using var conn = new SqlConnection(_connString);
                conn.Open();

                var sql = @"
                    SELECT
                        a.Id AS AssessmentId,
                        a.Code,
                        a.Title,
                        c.Name AS ClassroomName,
                        COUNT(DISTINCT sc.StudentId) AS TotalStudents,
                        COUNT(aa.Id) AS TotalAttempts,
                        COUNT(CASE WHEN aa.Status IN ('Submitted','PartiallyGraded','FullyGraded') THEN 1 END) AS CompletedAttempts,
                        COUNT(CASE WHEN aa.Status = 'InProgress' THEN 1 END) AS InProgressAttempts,
                        ISNULL(AVG(CASE WHEN aa.FinalScorePercent IS NOT NULL THEN CAST(aa.FinalScorePercent AS DECIMAL(10,2)) END), 0) AS AverageScorePercent,
                        COUNT(CASE WHEN aa.IsPassed = 1 THEN 1 END) AS PassedCount,
                        COUNT(CASE WHEN aa.IsPassed = 0 THEN 1 END) AS FailedCount
                    FROM Assessments a
                    JOIN AssessmentAssignment aas ON aas.AssessmentId = a.Id AND aas.IsActive = 1 AND aas.TargetType = 'Classroom'
                    JOIN Classroom c ON c.Id = aas.TargetId
                    LEFT JOIN StudentClassroom sc ON sc.ClassroomId = c.Id AND sc.IsActive = 1
                    LEFT JOIN AssessmentAttempt aa ON aa.AssessmentId = a.Id
                        AND aa.StudentId = sc.StudentId
                        AND aa.SchoolId = @SchoolId
                    WHERE aas.TargetId = @ClassroomId
                      AND a.SchoolId = @SchoolId
                      AND a.IsActive = 1
                    GROUP BY a.Id, a.Code, a.Title, c.Name
                    ORDER BY a.Title";

                var rows = (await conn.QueryAsync<ClassroomAssessmentPerformanceDto>(sql, new
                {
                    SchoolId = schoolId,
                    ClassroomId = classroomId
                })).ToList();

                foreach (var r in rows)
                {
                    r.PassRate = r.CompletedAttempts > 0
                        ? Math.Round((decimal)r.PassedCount / r.CompletedAttempts * 100, 1)
                        : 0;
                }

                return Ok($"{rows.Count} assessment(s) found", rows);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error fetching classroom assessment performance for {ClassroomId}", classroomId);
                return Bad("An error occurred while fetching classroom assessment performance", ResponseCode.ErrorOccured);
            }
        }
    }

    // ── Per-question analytics for one assessment — e.g. a WAEC-style exam
    // whose questions span multiple subjects/topics. Same concept as
    // QuizService.GetLessonQuizAnalytics, but a quiz's questions are all one
    // subject/topic by construction (it's attached to a single lesson), so
    // this carries SubjectName/TopicName per question and isn't scoped to a
    // lesson at all — an assessment's audience comes from AssessmentAssignment,
    // not from being embedded in a lesson.
    public async Task<BaseResponse> GetAssessmentAnalytics(Guid assessmentId, AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("RequestedBy", claims.UserId))
        {
            try
            {
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                var assessment = await _assessmentQuery.Get(assessmentId);
                if (assessment is null || assessment.SchoolId != schoolId || !assessment.IsActive)
                    return Bad("Assessment not found", ResponseCode.NotFound);

                using var conn = new SqlConnection(_connString);
                conn.Open();

                var aggSql = @"
                    SELECT
                        COUNT(*) AS TotalAttempts,
                        COUNT(DISTINCT StudentId) AS TotalStudents,
                        AVG(CAST(ISNULL(FinalScorePercent, 0) AS DECIMAL(10,2))) AS AverageScore,
                        SUM(CASE WHEN IsPassed = 1 THEN 1 ELSE 0 END) * 100.0 / NULLIF(COUNT(*), 0) AS PassRate
                    FROM AssessmentAttempt
                    WHERE AssessmentId = @AssessmentId
                      AND SchoolId = @SchoolId
                      AND Status IN ('Submitted','PartiallyGraded','FullyGraded')";

                var agg = (await conn.QueryAsync<AggregateAttemptDto>(aggSql, new
                {
                    AssessmentId = assessmentId,
                    SchoolId = schoolId
                })).FirstOrDefault();

                // Only counts answers the student actually attempted (IsSkipped = 0) —
                // a blank/skipped answer isn't a "response" to weigh the pass rate on.
                var questionSql = @"
                    SELECT
                        ans.QuestionId,
                        q.Title              AS QuestionTitle,
                        ans.QuestionType,
                        ans.MaxMarks,
                        q.SubjectId,
                        s.Subject            AS SubjectName,
                        q.TopicId,
                        ISNULL(t.Name, '')   AS TopicName,
                        AVG(CAST(ISNULL(ans.AutoMarksObtained, 0) + ISNULL(ans.ManualMarksObtained, 0) AS DECIMAL(10,2))) AS AverageMarksObtained,
                        SUM(CASE WHEN ISNULL(ans.AutoMarksObtained, 0) + ISNULL(ans.ManualMarksObtained, 0) = ans.MaxMarks THEN 1 ELSE 0 END) * 100.0 / NULLIF(COUNT(*), 0) AS SuccessRate,
                        COUNT(*)             AS TotalAttempts
                    FROM AssessmentAttemptAnswer ans
                    JOIN AssessmentAttempt att ON att.Id = ans.AttemptId
                    JOIN Questions q ON q.Id = ans.QuestionId
                    JOIN Subjects s ON s.Id = q.SubjectId
                    LEFT JOIN Topic t ON t.Id = q.TopicId
                    WHERE att.AssessmentId = @AssessmentId
                      AND ans.SchoolId = @SchoolId
                      AND att.Status IN ('Submitted','PartiallyGraded','FullyGraded')
                      AND ans.IsSkipped = 0
                    GROUP BY ans.QuestionId, q.Title, ans.QuestionType, ans.MaxMarks, q.SubjectId, s.Subject, q.TopicId, t.Name
                    ORDER BY SuccessRate ASC";

                var questionStats = (await conn.QueryAsync<AssessmentQuestionAnalyticsDto>(questionSql, new
                {
                    AssessmentId = assessmentId,
                    SchoolId = schoolId
                })).ToList();

                return Ok("Analytics retrieved", new AssessmentAnalyticsDto
                {
                    AssessmentId = assessmentId,
                    Code = assessment.Code,
                    Title = assessment.Title,
                    TotalStudents = agg?.TotalStudents ?? 0,
                    TotalAttempts = agg?.TotalAttempts ?? 0,
                    AverageScore = Math.Round(agg?.AverageScore ?? 0m, 2),
                    PassRate = Math.Round(agg?.PassRate ?? 0m, 2),
                    PerQuestionStats = questionStats
                });
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error fetching assessment analytics for {AssessmentId}", assessmentId);
                return Bad("An error occurred while fetching assessment analytics", ResponseCode.ErrorOccured);
            }
        }
    }

    public async Task<BaseResponse> GetTeacherAssessments(AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("RequestedBy", claims.UserId))
        {
            try
            {
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);
                if (!Guid.TryParse(claims.UserId, out var teacherId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                var sql = "SELECT " +
                    "a.Id AS AssessmentId, a.Code, a.Title, a.Description, " +
                    "ac.TimeLimitMinutes, ac.PassMarkPercent, ac.ShuffleQuestions, " +
                    "ac.ShowResultImmediately, ac.ShowCorrectAnswers, ac.ExpiresAt, " +
                    "(SELECT COUNT(*) FROM AssessmentQuestion WHERE AssessmentId = a.Id AND IsActive = 1) AS QuestionCount, " +
                    "a.CreatedAt " +
                    "FROM Assessments a " +
                    "JOIN AssessmentConfig ac ON ac.AssessmentId = a.Id AND ac.IsActive = 1 " +
                    "WHERE a.SchoolId = @SchoolId " +
                    "AND a.CreatedByUserId = @TeacherId " +
                    "ORDER BY a.CreatedAt DESC";

                var rows = await _assessmentQuery.QueryAsync<TeacherAssessmentDto>(sql, new Dictionary<string, object>
                {
                    { "SchoolId", schoolId },
                    { "TeacherId", teacherId }
                });

                return Ok($"{rows.Count()} assessment(s) found", rows.ToList());
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error fetching teacher assessments");
                return Bad("An error occurred while fetching teacher assessments", ResponseCode.ErrorOccured);
            }
        }
    }

    public async Task<BaseResponse> GetAssessmentAssignments(Guid assessmentId, AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("RequestedBy", claims.UserId))
        {
            try
            {
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                using var conn = new SqlConnection(_connString);
                conn.Open();

                var assessmentSql = "SELECT TOP 1 Id, Code, Title " +
                    "FROM Assessments " +
                    "WHERE Id = @AssessmentId AND SchoolId = @SchoolId";

                var assessment = await conn.QueryFirstOrDefaultAsync(
                    assessmentSql, new { AssessmentId = assessmentId, SchoolId = schoolId });

                if (assessment is null)
                    return Bad("Assessment not found", ResponseCode.NotFound);

                var sql = "SELECT " +
                    "aa.Id AS AssignmentId, aa.TargetType, aa.TargetId, aa.CreationDate AS AssignedAt " +
                    "FROM AssessmentAssignment aa " +
                    "WHERE aa.AssessmentId = @AssessmentId " +
                    "AND aa.SchoolId = @SchoolId " +
                    "AND aa.IsActive = 1 " +
                    "ORDER BY aa.TargetType, aa.CreationDate DESC";

                var assignments = await conn.QueryAsync<AssignmentTargetDto>(
                    sql, new { AssessmentId = assessmentId, SchoolId = schoolId });

                var dto = new AssessmentAssignmentsDto
                {
                    AssessmentId = assessment.Id,
                    Code = assessment.Code,
                    Title = assessment.Title,
                    Assignments = assignments.ToList()
                };

                return Ok("Assignments retrieved", dto);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error fetching assessment assignments");
                return Bad("An error occurred while fetching assignments", ResponseCode.ErrorOccured);
            }
        }
    }

    public async Task<BaseResponse> GetPendingGrading(AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("RequestedBy", claims.UserId))
        {
            try
            {
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);
                if (!Guid.TryParse(claims.UserId, out var teacherId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                var manualTypes = new[] { 2, 3, 5, 6, 7, 8 };

                using var conn = new SqlConnection(_connString);
                conn.Open();

                // Blind grading: the real student name is never selected or sent on this
                // endpoint. StudentLabel ("Student 3") is computed server-side, ranked by
                // each student's earliest attempt start within the assessment so the label
                // stays stable as later students submit (a newcomer is always appended at
                // the end rather than renumbering anyone already graded).
                var sql = @"
                    WITH Answers AS (
                        SELECT
                            aaa.Id AS AnswerId,
                            aaa.AttemptId,
                            a.Id AS AssessmentId,
                            a.Code AS AssessmentCode,
                            a.Title AS AssessmentTitle,
                            att.StudentId,
                            aaa.QuestionId,
                            q.Title AS QuestionTitle,
                            q.TextContent AS QuestionText,
                            aaa.QuestionType,
                            aaa.MaxMarks,
                            aaa.TypedAnswer,
                            aaa.BoardSessionId,
                            aaa.AudioUrl,
                            aaa.IsSkipped,
                            att.Status AS AttemptStatus,
                            aaa.CreationDate,
                            MIN(att.StartedAt) OVER (PARTITION BY a.Id, att.StudentId) AS StudentFirstStarted
                        FROM AssessmentAttemptAnswer aaa
                        JOIN AssessmentAttempt att ON att.Id = aaa.AttemptId
                        JOIN Assessments a ON a.Id = att.AssessmentId
                        JOIN Questions q ON q.Id = aaa.QuestionId
                        WHERE a.CreatedByUserId = @TeacherId
                          AND a.SchoolId = @SchoolId
                          AND aaa.ManualMarksObtained IS NULL
                          AND (
                                aaa.QuestionType IN @ManualTypes
                                -- A typed answer with no selected option was never auto-gradable,
                                -- regardless of what QuestionType got stored on the question
                                -- (e.g. a scanned question mistagged MultipleChoice with no options).
                                OR (aaa.SelectedOptionId IS NULL AND aaa.TypedAnswer IS NOT NULL AND aaa.TypedAnswer != '')
                              )
                          AND aaa.IsSkipped = 0
                          AND att.Status IN ('Submitted', 'PartiallyGraded')
                    )
                    SELECT
                        AnswerId, AttemptId, AssessmentId, AssessmentCode, AssessmentTitle,
                        StudentId,
                        'Student ' + CAST(DENSE_RANK() OVER (PARTITION BY AssessmentId ORDER BY StudentFirstStarted, StudentId) AS VARCHAR(10)) AS StudentLabel,
                        QuestionId, QuestionTitle, QuestionText, QuestionType, MaxMarks,
                        TypedAnswer, BoardSessionId, AudioUrl, IsSkipped, AttemptStatus
                    FROM Answers
                    ORDER BY CreationDate DESC";

                var rows = (await conn.QueryAsync<PendingAssessmentGradingDto>(sql,
                    new { TeacherId = teacherId, SchoolId = schoolId, ManualTypes = manualTypes })).ToList();

                foreach (var row in rows)
                {
                    if (!string.IsNullOrWhiteSpace(row.BoardSessionId))
                    {
                        var batches = await _boardRepo.GetStudentBatchesBySessionAsync(row.BoardSessionId);
                        row.Boards = batches.Select(b => new StudentBoardDataDto
                        {
                            BoardIndex = b.BoardIndex,
                            StrokeCount = b.StrokeCount,
                            Strokes = b.Strokes?.Select(s => (object)new
                            {
                                id = s.Id,
                                type = s.Type,
                                data = s.Data,
                                color = s.Color,
                                width = s.Width,
                                currentBoard = s.CurrentBoard,
                                timestamp = s.Timestamp,
                                duration = s.Duration,
                                startTime = s.StartTime,
                                endTime = s.EndTime
                            }).ToList() ?? new()
                        }).ToList();
                    }
                }

                return Ok($"{rows.Count} pending answer(s) found", rows);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error fetching pending assessment grading");
                return Bad("An error occurred while fetching pending grading", ResponseCode.ErrorOccured);
            }
        }
    }

    // One-off remediation for questions the AI scan pipeline mistagged as
    // MultipleChoice (QuestionType=1) when the source had no lettered options
    // — those saved with zero QuestionOptions rows, so any student answer is
    // necessarily free text, yet pre-existing AssessmentAttemptAnswer /
    // QuizAttemptAnswer rows still carry QuestionType=1, which used to hide
    // them from the manual-grading queue entirely. Downgrades the Questions
    // row to ShortAnswer and backfills already-submitted answers so they read
    // correctly, re-grading is unaffected since GetPendingGrading no longer
    // depends solely on the stored QuestionType. Scoped to the caller's school;
    // Admin/SuperAdmin only. Safe to re-run — only ever touches rows that still
    // show QuestionType=1 with no options.
    public async Task<BaseResponse> RemediateMistaggedObjectiveQuestions(AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("RequestedBy", claims.UserId))
        {
            try
            {
                if (!IsAdminRole(claims.Role))
                    return Bad("Only an Administrator or SuperAdministrator can run this", ResponseCode.Forbidden);
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                using var conn = new SqlConnection(_connString);
                await conn.OpenAsync();

                var affectedIds = (await conn.QueryAsync<Guid>(@"
                    SELECT q.Id
                    FROM Questions q
                    WHERE q.SchoolId = @SchoolId
                      AND q.QuestionType = 1
                      AND q.IsDeleted = 0
                      AND NOT EXISTS (
                        SELECT 1 FROM QuestionOptions qo
                        WHERE qo.QuestionId = q.Id AND qo.IsDeleted = 0 AND qo.IsActive = 1
                      )",
                    new { SchoolId = schoolId })).ToList();

                if (!affectedIds.Any())
                    return Ok("Nothing to remediate — no mistagged questions found", new
                    {
                        QuestionsFixed = 0,
                        AssessmentAnswersFixed = 0,
                        QuizAnswersFixed = 0
                    });

                var questionsFixed = await conn.ExecuteAsync(
                    "UPDATE Questions SET QuestionType = 2, ModifiedDate = @Now WHERE Id IN @Ids",
                    new { Ids = affectedIds, Now = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss") });

                var assessmentAnswersFixed = await conn.ExecuteAsync(@"
                    UPDATE AssessmentAttemptAnswer
                    SET QuestionType = 2
                    WHERE QuestionId IN @Ids AND QuestionType = 1 AND SelectedOptionId IS NULL",
                    new { Ids = affectedIds });

                var quizAnswersFixed = await conn.ExecuteAsync(@"
                    UPDATE QuizAttemptAnswer
                    SET QuestionType = 2
                    WHERE QuestionId IN @Ids AND QuestionType = 1 AND SelectedOptionId IS NULL",
                    new { Ids = affectedIds });

                _logger.Information(
                    "Remediated mistagged objective questions - SchoolId: {SchoolId}, " +
                    "Questions: {Questions}, AssessmentAnswers: {AssessmentAnswers}, QuizAnswers: {QuizAnswers}",
                    schoolId, questionsFixed, assessmentAnswersFixed, quizAnswersFixed);

                return Ok("Remediation complete", new
                {
                    QuestionsFixed = questionsFixed,
                    AssessmentAnswersFixed = assessmentAnswersFixed,
                    QuizAnswersFixed = quizAnswersFixed
                });
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error remediating mistagged objective questions");
                return Bad("An error occurred during remediation", ResponseCode.ErrorOccured);
            }
        }
    }

    public async Task<BaseResponse> GradeAnswer(Guid answerId, GradeAssessmentAnswerViewModel model, AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("RequestedBy", claims.UserId))
        {
            try
            {
                if (!Guid.TryParse(claims.UserId, out var teacherId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                using var conn = new SqlConnection(_connString);
                conn.Open();

                // Verify answer exists and belongs to an assessment created by this teacher
                var verifySql = @"
                    SELECT aaa.Id, aaa.MaxMarks, aaa.AttemptId, att.Status
                    FROM AssessmentAttemptAnswer aaa
                    JOIN AssessmentAttempt att ON att.Id = aaa.AttemptId
                    JOIN Assessments a ON a.Id = att.AssessmentId
                    WHERE aaa.Id = @AnswerId
                      AND a.SchoolId = @SchoolId
                      AND a.CreatedByUserId = @TeacherId";

                var answer = await conn.QueryFirstOrDefaultAsync(verifySql,
                    new { AnswerId = answerId, SchoolId = schoolId, TeacherId = teacherId });

                if (answer is null)
                    return Bad("Answer not found or not authorized to grade", ResponseCode.NotFound);

                if (answer.Status == "FullyGraded")
                    return Bad("This answer has already been graded", ResponseCode.Conflict);

                if (model.ManualMarksObtained < 0 || model.ManualMarksObtained > (decimal)answer.MaxMarks)
                    return Bad($"Marks must be between 0 and {answer.MaxMarks}", ResponseCode.BadRequest);

                var now = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");

                // Update the answer with manual marks
                await _answerCommand.UpdateTableColumnById(
                    new Dictionary<string, object>
                    {
                        { "ManualMarksObtained", model.ManualMarksObtained },
                        { "TeacherFeedback", (object?)model.TeacherFeedback ?? DBNull.Value },
                        { "GradedBy", teacherId },
                        { "GradedAt", now },
                        { "ModifiedDate", now }
                    },
                    new KeyValuePair<string, object>("Id", answerId));

                var attemptId = (Guid)answer.AttemptId;

                // Check if all manual-type answers in this attempt are now graded
                var pendingSql = @"
                    SELECT COUNT(1)
                    FROM AssessmentAttemptAnswer
                    WHERE AttemptId = @AttemptId
                      AND ManualMarksObtained IS NULL
                      AND (
                            QuestionType IN (2, 3, 5, 6, 7, 8)
                            OR (SelectedOptionId IS NULL AND TypedAnswer IS NOT NULL AND TypedAnswer != '')
                          )
                      AND IsSkipped = 0";

                var pendingCount = await conn.QueryFirstOrDefaultAsync<int>(pendingSql,
                    new { AttemptId = attemptId });

                if (pendingCount == 0)
                {
                    // All manual answers graded — recalculate and finalize
                    var scoreSql = @"
                        SELECT
                            ISNULL(SUM(AutoMarksObtained), 0) + ISNULL(SUM(ManualMarksObtained), 0) AS Obtained,
                            ISNULL(SUM(MaxMarks), 0) AS Total
                        FROM AssessmentAttemptAnswer
                        WHERE AttemptId = @AttemptId AND IsSkipped = 0";

                    var scores = await conn.QueryFirstOrDefaultAsync(scoreSql, new { AttemptId = attemptId });

                    decimal obtained = (decimal)(scores?.Obtained ?? 0);
                    decimal total = (decimal)(scores?.Total ?? 0);

                    var configSql = "SELECT TOP 1 PassMarkPercent FROM AssessmentConfig ac " +
                        "JOIN AssessmentAttempt at2 ON at2.AssessmentId = ac.AssessmentId " +
                        "WHERE at2.Id = @AttemptId AND ac.IsActive = 1";

                    var passMark = await conn.QueryFirstOrDefaultAsync<int?>(configSql, new { AttemptId = attemptId });

                    decimal finalScore = total > 0
                        ? Math.Round((obtained / total) * 100, 2)
                        : 0m;

                    bool isPassed = finalScore >= (passMark ?? 50);

                    await _attemptCommand.UpdateTableColumnById(
                        new Dictionary<string, object>
                        {
                            { "ManualMarksObtained", obtained },
                            { "TotalMarks", total },
                            { "FinalScorePercent", finalScore },
                            { "IsPassed", isPassed },
                            { "Status", "FullyGraded" },
                            { "ModifiedDate", now }
                        },
                        new KeyValuePair<string, object>("Id", attemptId));

                    _logger.Information(
                        "Assessment FullyGraded - AttemptId: {AttemptId}, GradedBy: {GradedBy}",
                        attemptId, teacherId);

                    return Ok("Answer graded. All manual answers graded — attempt finalized",
                        new { AnswerId = answerId, AttemptStatus = "FullyGraded" });
                }

                // Some manual answers still pending
                if (answer.Status == "Submitted")
                {
                    await _attemptCommand.UpdateTableColumnById(
                        new Dictionary<string, object>
                        {
                            { "Status", "PartiallyGraded" },
                            { "ModifiedDate", now }
                        },
                        new KeyValuePair<string, object>("Id", attemptId));
                }

                _logger.Information(
                    "Answer graded - AnswerId: {AnswerId}, AttemptId: {AttemptId}, GradedBy: {GradedBy}",
                    answerId, attemptId, teacherId);

                return Ok("Answer graded successfully",
                    new { AnswerId = answerId, AttemptStatus = "PartiallyGraded" });
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error grading assessment answer - AnswerId: {AnswerId}", answerId);
                return Bad("An error occurred while grading the answer", ResponseCode.ErrorOccured);
            }
        }
    }

    public async Task<BaseResponse> GetAttemptHistory(Guid assessmentId, AuthenticatedUserClaims claims)
    {
        using (LogContext.PushProperty("RequestedBy", claims.UserId))
        {
            try
            {
                if (!Guid.TryParse(claims.UserId, out var studentId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);
                if (!Guid.TryParse(claims.SchoolId, out var schoolId))
                    return Bad("Invalid authentication", ResponseCode.Unauthorized);

                using var conn = new SqlConnection(_connString);
                conn.Open();

                var sql = "SELECT " +
                    "Id AS AttemptId, AttemptNumber, IsOfficial, Status, " +
                    "FinalScorePercent, IsPassed, TimeTakenSeconds, SubmittedAt " +
                    "FROM AssessmentAttempt " +
                    "WHERE AssessmentId = @AssessmentId " +
                    "AND StudentId = @StudentId " +
                    "AND SchoolId = @SchoolId " +
                    "ORDER BY AttemptNumber DESC";

                var attempts = await conn.QueryAsync<AssessmentAttemptDto>(
                    sql, new { AssessmentId = assessmentId, StudentId = studentId, SchoolId = schoolId });

                return Ok($"{attempts.Count()} attempt(s) found", attempts.ToList());
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error fetching attempt history");
                return Bad("An error occurred while fetching history", ResponseCode.ErrorOccured);
            }
        }
    }
}
