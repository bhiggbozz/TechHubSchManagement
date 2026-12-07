using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace TechHub.Core.ViewModel.classroom;

public class CreateAssessmentViewModel
{
	public string Title { get; set; }
	public string? Description { get; set; }
	public Guid SchoolId { get; set; }
	public int TimeLimitMinutes { get; set; }
	public bool ShuffleQuestions { get; set; }
	public int PassMarkPercent { get; set; } = 50;
	public bool ShowResultImmediately { get; set; } = true;
	public bool ShowCorrectAnswers { get; set; } = false;
	public DateTime? ExpiresAt { get; set; }
	public int EasyMarks { get; set; } = 1;
	public int MediumMarks { get; set; } = 2;
	public int HardMarks { get; set; } = 3;
	public int ExamLevelMarks { get; set; } = 5;
	public List<Guid> QuestionIds { get; set; } = new();
}

public class AssignAssessmentViewModel
{
	public Guid AssessmentId { get; set; }
	public string TargetType { get; set; } // Student | Subject | Classroom
	public List<Guid> TargetIds { get; set; } = new();
}

public class StudentAssessmentScoreDto
{
    public Guid AssessmentId { get; set; }
    public string Code { get; set; }
    public string Title { get; set; }
    public string? Description { get; set; }
    public int TimeLimitMinutes { get; set; }
    public int QuestionCount { get; set; }
    public int TotalMarks { get; set; }
    public Guid? AttemptId { get; set; }
    public int? AttemptNumber { get; set; }
    public bool? IsOfficial { get; set; }
    public decimal? FinalScorePercent { get; set; }
    public decimal? AutoMarksObtained { get; set; }
    public decimal? ManualMarksObtained { get; set; }
    public bool? IsPassed { get; set; }
    public string Status { get; set; } // NotStarted | InProgress | Submitted | PartiallyGraded | FullyGraded
    public int? TimeTakenSeconds { get; set; }
    public string? StartedAt { get; set; }
    public string? SubmittedAt { get; set; }
}

public class AssessmentListItemDto
{
	public Guid AssessmentId { get; set; }
	public string Code { get; set; }
	public string Title { get; set; }
	public string? Description { get; set; }
	public int TimeLimitMinutes { get; set; }
	public int QuestionCount { get; set; }
	public int? AttemptNumber { get; set; }
	public decimal? FinalScorePercent { get; set; }
	public bool? IsPassed { get; set; }
	public string Status { get; set; } // NotStarted | InProgress | Completed
}

public class AssessmentDetailDto
{
	public Guid AssessmentId { get; set; }
	public string Code { get; set; }
	public string Title { get; set; }
	public string? Description { get; set; }
	public int TimeLimitMinutes { get; set; }
	public int PassMarkPercent { get; set; }
	public bool ShuffleQuestions { get; set; }
	public bool ShowResultImmediately { get; set; }
	public bool ShowCorrectAnswers { get; set; }
	public DateTime? ExpiresAt { get; set; }
	public int QuestionCount { get; set; }
	public int TotalMarks { get; set; }
	public List<AssessmentQuestionDto> Questions { get; set; } = new();
}

public class AssessmentQuestionDto
{
	public Guid QuestionId { get; set; }
	public string Title { get; set; }
	public string TextContent { get; set; }
	public int QuestionType { get; set; }
	public int DifficultyLevel { get; set; }
	public decimal MarksAllocation { get; set; }
	public int DisplayOrder { get; set; }
	public string? ImageUrl { get; set; }
	public string? SnapshotUrl { get; set; }
	public Guid? BoardSessionId { get; set; }
	public bool HasBoardSession { get; set; }
	public bool HasMedia { get; set; }
	public bool HasAudio { get; set; }
	public List<AssessmentOptionDto> Options { get; set; } = new();
}

public class AssessmentOptionDto
{
	public Guid QuestionId { get; set; }
	public Guid OptionId { get; set; }
	public string OptionLabel { get; set; }
	public string OptionText { get; set; }
}

public class SubmitAssessmentAnswerViewModel
{
	public Guid AttemptId { get; set; }
	public Guid QuestionId { get; set; }
	public Guid? SelectedOptionId { get; set; }
	public string? TypedAnswer { get; set; }
	public string? BoardSessionId { get; set; }
	public List<AnswerBoardInput> Boards { get; set; } = new();
	public string? AudioUrl { get; set; }
	public bool IsSkipped { get; set; }
}

public class SubmitAssessmentBatchViewModel
{
	public List<SubmitAssessmentAnswerViewModel> Answers { get; set; } = new();
}

public class AnswerBoardInput
{
	public string BoardSessionId { get; set; }
	public int? BoardIndex { get; set; }
	public string? BoardLabel { get; set; }
}

public class AssessmentAttemptDto
{
	public Guid AttemptId { get; set; }
	public int AttemptNumber { get; set; }
	public bool IsOfficial { get; set; }
	public string Status { get; set; }
	public decimal? FinalScorePercent { get; set; }
	public bool? IsPassed { get; set; }
	public int? TimeTakenSeconds { get; set; }
	public string? SubmittedAt { get; set; }
}

public class AssessmentResultDto
{
	public Guid AttemptId { get; set; }
	public string AssessmentCode { get; set; }
	public string Title { get; set; }
	public int AttemptNumber { get; set; }
	public bool IsOfficial { get; set; }
	public decimal TotalMarks { get; set; }
	public decimal AutoMarksObtained { get; set; }
	public decimal ManualMarksObtained { get; set; }
	// Nullable to match AssessmentAttempt.FinalScorePercent — null before the
	// attempt is graded, not 0%. Assigning a real DB null into a non-nullable
	// decimal here previously crashed GetResult outright for any ungraded attempt.
	public decimal? FinalScorePercent { get; set; }
	public bool? IsPassed { get; set; }
	public string Status { get; set; }
	public string? SubmittedAt { get; set; }
	// Rank among every student's OFFICIAL attempt at this assessment (RANK(), so
	// ties share a position and the next distinct score skips ahead — e.g. two
	// students tied for 2nd are both "2nd", the next best is "4th"). Null when
	// the caller has no completed official attempt yet, so can't be ranked —
	// not the same as being ranked last.
	public int? Position { get; set; }
	public int TotalStudents { get; set; }
	public List<AssessmentAnswerResultDto> Answers { get; set; } = new();
}

public class AssessmentAnswerResultDto
{
	public Guid QuestionId { get; set; }
	public int QuestionType { get; set; }
	public decimal MaxMarks { get; set; }
	public decimal MarksObtained { get; set; }
	public bool? IsCorrect { get; set; }
	public string? TypedAnswer { get; set; }
	public string? TeacherFeedback { get; set; }
	public bool IsSkipped { get; set; }
	public string? QuestionTitle { get; set; }
	public string? QuestionText { get; set; }
	public string? SelectedOptionText { get; set; }
	public string? SelectedOptionLabel { get; set; }
	public string? CorrectOptionText { get; set; }
	public string? CorrectOptionLabel { get; set; }
}

public class AssignedAssessmentItemDto
{
	public Guid AssessmentId { get; set; }
	public string Code { get; set; }
	public string Title { get; set; }
	public string? Description { get; set; }
	public DateTime? ExpiresAt { get; set; }
	public List<AssignmentTargetDto> Targets { get; set; } = new();
}

public class AssignmentTargetDto
{
	public Guid AssignmentId { get; set; }
	public string TargetType { get; set; }
	public Guid TargetId { get; set; }
	public string AssignedAt { get; set; }
}

public class TeacherAssessmentDto
{
	public Guid AssessmentId { get; set; }
	public string Code { get; set; }
	public string Title { get; set; }
	public string? Description { get; set; }
	public int TimeLimitMinutes { get; set; }
	public int PassMarkPercent { get; set; }
	public bool ShuffleQuestions { get; set; }
	public bool ShowResultImmediately { get; set; }
	public bool ShowCorrectAnswers { get; set; }
	public DateTime? ExpiresAt { get; set; }
	public int QuestionCount { get; set; }
	public string CreatedAt { get; set; }
}

public class AssessmentAssignmentsDto
{
	public Guid AssessmentId { get; set; }
	public string Code { get; set; }
	public string Title { get; set; }
	public List<AssignmentTargetDto> Assignments { get; set; } = new();
}

public class GradeAssessmentAnswerViewModel
{
	public decimal ManualMarksObtained { get; set; }
	public string? TeacherFeedback { get; set; }
}

public class PendingAssessmentGradingDto
{
	public Guid AnswerId { get; set; }
	public Guid AttemptId { get; set; }
	public Guid AssessmentId { get; set; }
	public string AssessmentCode { get; set; }
	public string AssessmentTitle { get; set; }
	public Guid StudentId { get; set; }
	public string StudentLabel { get; set; }
	public Guid QuestionId { get; set; }
	public string QuestionTitle { get; set; }
	public string QuestionText { get; set; }
	public int QuestionType { get; set; }
	public decimal MaxMarks { get; set; }
	public string? TypedAnswer { get; set; }
	public string? BoardSessionId { get; set; }
	public string? AudioUrl { get; set; }
	public bool IsSkipped { get; set; }
	public string AttemptStatus { get; set; }
	public List<StudentBoardDataDto> Boards { get; set; } = new();
}

public class StudentBoardDataDto
{
	public int BoardIndex { get; set; }
	public int StrokeCount { get; set; }
	public List<object> Strokes { get; set; } = new();
}

public class ClassroomAssessmentPerformanceDto
{
	public Guid AssessmentId { get; set; }
	public string Code { get; set; } = string.Empty;
	public string Title { get; set; } = string.Empty;
	public string ClassroomName { get; set; } = string.Empty;
	public int TotalStudents { get; set; }
	public int TotalAttempts { get; set; }
	public int CompletedAttempts { get; set; }
	public int InProgressAttempts { get; set; }
	public decimal AverageScorePercent { get; set; }
	public int PassedCount { get; set; }
	public int FailedCount { get; set; }
	public decimal PassRate { get; set; }
}

// ── Per-question analytics for a standalone Assessment (e.g. a WAEC-style exam
// whose questions span multiple subjects/topics) — same concept as
// QuizAnalyticsDto/QuestionAnalyticsDto (CreateQuizViewModel.cs), but a quiz's
// questions are all one subject/topic by construction so that DTO has no need
// for SubjectName/TopicName per row. An assessment's do, so this one carries them.
public class AssessmentQuestionAnalyticsDto
{
	public Guid QuestionId { get; set; }
	public string QuestionTitle { get; set; } = string.Empty;
	public int QuestionType { get; set; }
	public decimal MaxMarks { get; set; }
	public Guid SubjectId { get; set; }
	public string SubjectName { get; set; } = string.Empty;
	public Guid? TopicId { get; set; }
	public string TopicName { get; set; } = string.Empty;
	public decimal AverageMarksObtained { get; set; }
	// % of respondents who scored exactly MaxMarks on this question — same
	// exact-full-marks definition as the quiz version, not a partial-credit
	// threshold. See AverageMarksObtained alongside it for partial-credit signal.
	public decimal SuccessRate { get; set; }
	// Students who actually answered (IsSkipped = 0) — not the full assigned
	// roster, and not students who left it blank.
	public int TotalAttempts { get; set; }
}

public class AssessmentAnalyticsDto
{
	public Guid AssessmentId { get; set; }
	public string Code { get; set; } = string.Empty;
	public string Title { get; set; } = string.Empty;
	public int TotalStudents { get; set; }
	public int TotalAttempts { get; set; }
	public decimal AverageScore { get; set; }
	public decimal PassRate { get; set; }
	public List<AssessmentQuestionAnalyticsDto> PerQuestionStats { get; set; } = new();
}
