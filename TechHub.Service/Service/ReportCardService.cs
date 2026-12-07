using Dapper;
using Serilog;
using Serilog.Context;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TechHub.BackgroundJobs.Interfaces;
using TechHub.Core;
using TechHub.Core.Entities;
using TechHub.Core.Enum;
using TechHub.Core.Helper;
using TechHub.Core.Model;
using TechHub.Core.ViewModel.ReportCardModels;
using TechHub.Service.Interface;
using TechHub.Service.Service.DatabaseService;

namespace TechHub.Service.Service
{
	/// <summary>
	/// Term report cards. A subject's score is built from items (a Quiz, an Assessment or a manual entry); each item has a
	/// fixed percentage or shares what is left, and an attempt rule (First / Highest / Latest). What happens to an item a student
	/// missed is one rule per subject (Skip by default, or count as zero). The arithmetic lives in <see cref="ReportScoring"/>.
	/// </summary>
	public partial class ReportCardService : IReportCardService
	{
		private const int MaxItemsPerSubject = 20;
		private const int MaxBehaviourItems = 30;

		private static readonly string[] AllStaff = { "HeadTeacher", "ClassTeacher", "Administrator", "SuperAdministrator" };

		public static readonly (string Grade, decimal Min, string Meaning)[] DefaultBands =
		{
			("A", 70m, "Excellent"), ("B", 60m, "Very good"), ("C", 50m, "Good"),
			("D", 45m, "Fair"), ("E", 40m, "Pass"), ("F", 0m, "Fail")
		};

		public static readonly string[] DefaultBehaviourItems =
		{
			"Punctuality", "Neatness", "Politeness", "Honesty", "Attentiveness", "Teamwork",
			"Leadership", "Self-control", "Initiative", "Handwriting", "Sports", "Creativity"
		};

		private readonly IQueryRepository<ReportCard> _query;
		private readonly IDbTransactionScopeFactory _scopeFactory;
		private readonly IBackgroundJobService _jobs;
		private readonly ILogger _logger;

		public ReportCardService(
			IQueryRepository<ReportCard> query,
			IDbTransactionScopeFactory scopeFactory,
			IBackgroundJobService jobs,
			ILogger logger)
		{
			_query = query;
			_scopeFactory = scopeFactory;
			_jobs = jobs;
			_logger = logger;
		}

		#region Settings

		public async Task<BaseResponse> GetSettingsAsync(AuthenticatedUserClaims claims)
		{
			using (LogContext.PushProperty("RequestedBy", claims?.UserId))
			{
				try
				{
					if (!TryCaller(claims, out _, out var schoolId, out var role))
						return Fail(ResponseCode.Unauthorized, "Invalid user context");
					if (!AllStaff.Contains(role))
						return Fail(ResponseCode.Forbidden, "Only staff can view the report card settings");

					return Ok("Report card settings", await LoadSettingsAsync(schoolId));
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: error reading settings");
					return ErrorFail(ex, "An error occurred while reading the report card settings");
				}
			}
		}

		public async Task<BaseResponse> SaveSettingsAsync(SaveReportSettingsViewModel model, AuthenticatedUserClaims claims)
		{
			using (LogContext.PushProperty("RequestedBy", claims?.UserId))
			{
				try
				{
					if (!TryCaller(claims, out var userId, out var schoolId, out var role))
						return Fail(ResponseCode.Unauthorized, "Invalid user context");
					var denied = await CheckCanManageSettingsAsync(userId, schoolId, role);
					if (denied != null) return denied;
					if (model is null) return Fail(ResponseCode.BadRequest, "Settings are required");

					if (model.CaMaxMarks + model.ExamMaxMarks != 100)
						return Fail(ResponseCode.BadRequest, "CA marks and exam marks must add up to 100");

					List<(string Grade, decimal Min, decimal Max, string? Meaning)>? bands = null;
					if (model.GradeBands != null)
					{
						var cleaned = model.GradeBands
							.Select(b => (Grade: (b.Grade ?? string.Empty).Trim(), b.MinScore, Meaning: string.IsNullOrWhiteSpace(b.Meaning) ? null : b.Meaning!.Trim()))
							.ToList();
						if (cleaned.Count < 1 || cleaned.Count > 15)
							return Fail(ResponseCode.BadRequest, "Give between 1 and 15 grades");
						if (cleaned.Any(b => b.Grade.Length == 0))
							return Fail(ResponseCode.BadRequest, "Every grade needs a name");
						if (cleaned.Select(b => b.Grade.ToLowerInvariant()).Distinct().Count() != cleaned.Count)
							return Fail(ResponseCode.BadRequest, "Grade names must be different");
						if (cleaned.Select(b => b.MinScore).Distinct().Count() != cleaned.Count)
							return Fail(ResponseCode.BadRequest, "Two grades cannot start at the same score");
						if (cleaned.All(b => b.MinScore != 0m))
							return Fail(ResponseCode.BadRequest, "The lowest grade must start at 0 so every score has a grade");

						var asc = cleaned.OrderBy(b => b.MinScore).ToList();
						bands = asc.Select((b, i) => (b.Grade, b.MinScore, i + 1 < asc.Count ? asc[i + 1].MinScore - 0.01m : 100m, b.Meaning)).ToList();
					}

					List<string>? behaviour = null;
					if (model.BehaviourItems != null)
					{
						behaviour = model.BehaviourItems.Select(x => (x ?? string.Empty).Trim()).Where(x => x.Length > 0).ToList();
						if (behaviour.Count > MaxBehaviourItems)
							return Fail(ResponseCode.BadRequest, $"At most {MaxBehaviourItems} behaviour items");
						if (behaviour.Any(x => x.Length > 100))
							return Fail(ResponseCode.BadRequest, "A behaviour item can be at most 100 characters");
						if (behaviour.Select(x => x.ToLowerInvariant()).Distinct().Count() != behaviour.Count)
							return Fail(ResponseCode.BadRequest, "Behaviour items must be different");
					}

					using (var scope = _scopeFactory.Create("DbConnectionString"))
					{
						try
						{
							var updated = await scope.Connection.ExecuteAsync(
								@"UPDATE ReportCardSettings SET CaMaxMarks=@Ca, ExamMaxMarks=@Exam, RatingMax=@Rating, AnnualSummary=@Annual,
								         TemplateKey=@TemplateKey, TemplateOptions=@TemplateOptions, DefaultAdditionalInfo=@AdditionalInfo,
								         CaEnabled=@CaEnabled, CaTemplateKey=@CaTemplateKey, CaTemplateOptions=@CaTemplateOptions, UpdatedBy=@UserId, UpdatedAt=GETUTCDATE()
								  WHERE SchoolId=@SchoolId",
								new { Ca = model.CaMaxMarks, Exam = model.ExamMaxMarks, Rating = model.RatingMax, Annual = model.AnnualSummary,
									model.TemplateKey, model.TemplateOptions, AdditionalInfo = model.DefaultAdditionalInfo,
									CaEnabled = model.CaEnabled, model.CaTemplateKey, model.CaTemplateOptions, UserId = userId, SchoolId = schoolId }, scope.Transaction);
							if (updated == 0)
								await scope.Connection.ExecuteAsync(
									@"INSERT INTO ReportCardSettings (Id, SchoolId, CaMaxMarks, ExamMaxMarks, RatingMax, AnnualSummary, TemplateKey, TemplateOptions, DefaultAdditionalInfo, CaEnabled, CaTemplateKey, CaTemplateOptions, UpdatedBy)
									  VALUES (NEWID(), @SchoolId, @Ca, @Exam, @Rating, @Annual, @TemplateKey, @TemplateOptions, @AdditionalInfo, @CaEnabled, @CaTemplateKey, @CaTemplateOptions, @UserId)",
									new { Ca = model.CaMaxMarks, Exam = model.ExamMaxMarks, Rating = model.RatingMax, Annual = model.AnnualSummary,
										model.TemplateKey, model.TemplateOptions, AdditionalInfo = model.DefaultAdditionalInfo,
										CaEnabled = model.CaEnabled, model.CaTemplateKey, model.CaTemplateOptions, UserId = userId, SchoolId = schoolId }, scope.Transaction);

							if (bands != null)
							{
								await scope.Connection.ExecuteAsync("DELETE FROM ReportGradeBand WHERE SchoolId=@SchoolId", new { SchoolId = schoolId }, scope.Transaction);
								await scope.Connection.ExecuteAsync(
									"INSERT INTO ReportGradeBand (Id, SchoolId, Grade, MinScore, MaxScore, Meaning, SortOrder) VALUES (NEWID(), @SchoolId, @Grade, @Min, @Max, @Meaning, @Sort)",
									bands.OrderByDescending(b => b.Min).Select((b, i) => new { SchoolId = schoolId, b.Grade, b.Min, b.Max, b.Meaning, Sort = i + 1 }), scope.Transaction);
							}

							if (behaviour != null)
							{
								await scope.Connection.ExecuteAsync("DELETE FROM ReportBehaviourItem WHERE SchoolId=@SchoolId", new { SchoolId = schoolId }, scope.Transaction);
								await scope.Connection.ExecuteAsync(
									"INSERT INTO ReportBehaviourItem (Id, SchoolId, Name, SortOrder) VALUES (NEWID(), @SchoolId, @Name, @Sort)",
									behaviour.Select((n, i) => new { SchoolId = schoolId, Name = n, Sort = i + 1 }), scope.Transaction);
							}

							await scope.CommitAsync();
						}
						catch
						{
							try { await scope.RollbackAsync(); } catch { }
							throw;
						}
					}

					_logger.Information("ReportCard: settings saved for school {SchoolId} by {UserId}", schoolId, userId);
					return Ok("Report card settings saved", await LoadSettingsAsync(schoolId));
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: error saving settings");
					return ErrorFail(ex, "An error occurred while saving the report card settings");
				}
			}
		}

		private class SettingsRow
		{
			public int CaMaxMarks { get; set; } = 40;
			public int ExamMaxMarks { get; set; } = 60;
			public int RatingMax { get; set; } = 5;
			public bool AnnualSummary { get; set; }
			public string? TemplateKey { get; set; }
			public string? TemplateOptions { get; set; }
			public string? DefaultAdditionalInfo { get; set; }
			public bool CaEnabled { get; set; }
			public string? CaTemplateKey { get; set; }
			public string? CaTemplateOptions { get; set; }
		}

		private class BandRow
		{
			public string Grade { get; set; } = string.Empty;
			public decimal MinScore { get; set; }
			public decimal MaxScore { get; set; }
			public string? Meaning { get; set; }
		}

		private class SettingsBundle
		{
			public SettingsRow Settings { get; set; } = new();
			public List<BandRow> Bands { get; set; } = new();
			public List<string> Behaviour { get; set; } = new();
			public bool IsCustomised { get; set; }
		}

		private async Task<SettingsBundle> LoadSettingsBundleAsync(Guid schoolId)
		{
			var p = new Dictionary<string, object> { { "SchoolId", schoolId } };
			var row = (await _query.QueryAsync<SettingsRow>(
				"SELECT CaMaxMarks, ExamMaxMarks, RatingMax, AnnualSummary, TemplateKey, TemplateOptions, DefaultAdditionalInfo, CaEnabled, CaTemplateKey, CaTemplateOptions FROM ReportCardSettings WHERE SchoolId=@SchoolId", p)).FirstOrDefault();
			var bands = (await _query.QueryAsync<BandRow>(
				"SELECT Grade, MinScore, MaxScore, Meaning FROM ReportGradeBand WHERE SchoolId=@SchoolId ORDER BY MinScore DESC", p)).ToList();
			var behaviour = (await _query.QueryAsync<string>(
				"SELECT Name FROM ReportBehaviourItem WHERE SchoolId=@SchoolId AND IsActive=1 ORDER BY SortOrder", p)).ToList();

			var bundle = new SettingsBundle { Settings = row ?? new SettingsRow(), IsCustomised = row != null };
			if (bands.Count == 0)
			{
				var asc = DefaultBands.OrderBy(b => b.Min).ToList();
				bands = asc.Select((b, i) => new BandRow { Grade = b.Grade, MinScore = b.Min, MaxScore = i + 1 < asc.Count ? asc[i + 1].Min - 0.01m : 100m, Meaning = b.Meaning })
					.OrderByDescending(b => b.MinScore).ToList();
			}
			bundle.Bands = bands;
			bundle.Behaviour = behaviour.Count > 0 ? behaviour : DefaultBehaviourItems.ToList();
			return bundle;
		}

		private async Task<object> LoadSettingsAsync(Guid schoolId)
		{
			var b = await LoadSettingsBundleAsync(schoolId);
			return new
			{
				isCustomised = b.IsCustomised,
				caMaxMarks = b.Settings.CaMaxMarks,
				examMaxMarks = b.Settings.ExamMaxMarks,
				ratingMax = b.Settings.RatingMax,
				annualSummary = b.Settings.AnnualSummary,
				templateKey = b.Settings.TemplateKey,
				templateOptions = b.Settings.TemplateOptions,
				defaultAdditionalInfo = b.Settings.DefaultAdditionalInfo,
				caEnabled = b.Settings.CaEnabled,
				caTemplateKey = b.Settings.CaTemplateKey,
				caTemplateOptions = b.Settings.CaTemplateOptions,
				gradeBands = b.Bands.Select(x => new { grade = x.Grade, minScore = x.MinScore, maxScore = x.MaxScore, meaning = x.Meaning }),
				behaviourItems = b.Behaviour
			};
		}

		/// <summary>SuperAdministrator always can; an Administrator needs the ManageReportCards flag.</summary>
		private async Task<BaseResponse?> CheckCanManageSettingsAsync(Guid userId, Guid schoolId, string role)
		{
			if (string.Equals(role, nameof(UserRole.SuperAdministrator), StringComparison.OrdinalIgnoreCase))
				return null;
			if (!string.Equals(role, nameof(UserRole.Administrator), StringComparison.OrdinalIgnoreCase))
				return Fail(ResponseCode.Forbidden, "Only administrators can change the report card settings");

			var mask = (await _query.QueryAsync<int>(
				"SELECT Permissions FROM AdminPermissions WHERE UserId=@UserId AND SchoolId=@SchoolId AND IsActive=1",
				new Dictionary<string, object> { { "UserId", userId }, { "SchoolId", schoolId } })).FirstOrDefault();
			if (!((AdminPermission)mask).HasPermission(AdminPermission.ManageReportCards))
				return Fail(ResponseCode.Forbidden, "You don't have permission to manage report cards. Contact your SuperAdministrator.");
			return null;
		}

		#endregion

		#region Score items

		private class ItemRow
		{
			public Guid Id { get; set; }
			public string ItemType { get; set; } = string.Empty;
			public string? SourceId { get; set; }
			public string Name { get; set; } = string.Empty;
			public decimal? FixedWeight { get; set; }
			public bool IsExam { get; set; }
			public string AttemptRule { get; set; } = "First";
			public int DisplayOrder { get; set; }
		}

		private class CandidateRow
		{
			public string SourceId { get; set; } = string.Empty;
			public string ItemType { get; set; } = string.Empty;
			public string Name { get; set; } = string.Empty;
			public bool InTerm { get; set; }
		}

		public async Task<BaseResponse> GetCandidatesAsync(Guid classroomId, Guid subjectId, Guid termId, AuthenticatedUserClaims claims)
		{
			using (LogContext.PushProperty("RequestedBy", claims?.UserId))
			{
				try
				{
					var (fail, userId, schoolId) = await GuardSubjectAsync(claims, classroomId, subjectId, termId);
					if (fail != null) return fail;

					var p = new Dictionary<string, object> { { "S", schoolId }, { "C", classroomId }, { "Sub", subjectId }, { "T", termId } };
					var quizzes = (await _query.QueryAsync<CandidateRow>(
						@"SELECT DISTINCT q.Code AS SourceId, 'Quiz' AS ItemType, ISNULL(NULLIF(l.Aim, ''), q.Code) AS Name,
						         CAST(CASE WHEN q.TermId = @T THEN 1 ELSE 0 END AS BIT) AS InTerm
						  FROM LessonContent l
						  JOIN Quiz q ON q.Code = l.QuizCode AND q.SchoolId = l.SchoolId AND q.IsActive = 1
						  WHERE l.SchoolId = @S AND l.ClassroomId = @C AND l.SubjectId = @Sub AND l.IsActive = 1
						    AND l.QuizCode IS NOT NULL AND l.QuizCode <> ''", p)).ToList();
					var assessments = (await _query.QueryAsync<CandidateRow>(
						@"SELECT CONVERT(NVARCHAR(50), a.Id) AS SourceId, 'Assessment' AS ItemType, a.Title AS Name,
						         CAST(CASE WHEN a.TermId = @T THEN 1 ELSE 0 END AS BIT) AS InTerm
						  FROM Assessments a
						  WHERE a.SchoolId = @S AND a.IsActive = 1 AND ISNULL(a.IsDeleted, 0) = 0
						    AND EXISTS (SELECT 1 FROM AssessmentAssignments aa WHERE aa.AssessmentId = a.Id
						                AND ((aa.TargetType = 'Classroom' AND aa.TargetId = @C) OR (aa.TargetType = 'Subject' AND aa.TargetId = @Sub)))", p)).ToList();

					return Ok("Quizzes and assessments you can use", new
					{
						quizzes = quizzes.OrderByDescending(x => x.InTerm).ThenBy(x => x.Name).Select(x => new { sourceId = x.SourceId, name = x.Name, inTerm = x.InTerm }),
						assessments = assessments.OrderByDescending(x => x.InTerm).ThenBy(x => x.Name).Select(x => new { sourceId = x.SourceId, name = x.Name, inTerm = x.InTerm })
					});
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: error listing candidate items");
					return ErrorFail(ex, "An error occurred while listing the quizzes and assessments");
				}
			}
		}

		public async Task<BaseResponse> GetItemsAsync(Guid classroomId, Guid subjectId, Guid termId, AuthenticatedUserClaims claims)
		{
			using (LogContext.PushProperty("RequestedBy", claims?.UserId))
			{
				try
				{
					var (fail, _, schoolId) = await GuardSubjectAsync(claims, classroomId, subjectId, termId);
					if (fail != null) return fail;
					return Ok("Score items", await ItemsPayloadAsync(schoolId, classroomId, subjectId, termId));
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: error reading score items");
					return ErrorFail(ex, "An error occurred while reading the score items");
				}
			}
		}

		private async Task<object> ItemsPayloadAsync(Guid schoolId, Guid classroomId, Guid subjectId, Guid termId)
		{
			var items = await LoadItemsAsync(classroomId, subjectId, termId);
			var rule = await LoadMissedRuleAsync(classroomId, subjectId, termId);
			var ca = items.Where(i => !i.IsExam).Select(ToScoringItem).ToList();
			var full = ReportScoring.Weights(ca, _ => true, false);
			return new
			{
				missedRule = rule,
				items = items.Select(i => new
				{
					id = i.Id, itemType = i.ItemType, sourceId = i.SourceId, name = i.Name, fixedWeight = i.FixedWeight, isExam = i.IsExam,
					attemptRule = i.AttemptRule, displayOrder = i.DisplayOrder,
					effectiveWeight = full.TryGetValue(i.Id, out var w) ? ReportScoring.Round(w) : (decimal?)null
				})
			};
		}

		public async Task<BaseResponse> SaveItemsAsync(SaveScoreItemsViewModel model, AuthenticatedUserClaims claims)
		{
			using (LogContext.PushProperty("RequestedBy", claims?.UserId))
			{
				try
				{
					if (model is null) return Fail(ResponseCode.BadRequest, "Items are required");
					var (fail, userId, schoolId) = await GuardSubjectAsync(claims, model.ClassroomId, model.SubjectId, model.TermId);
					if (fail != null) return fail;

					var input = model.Items ?? new List<ScoreItemInput>();
					if (input.Count > MaxItemsPerSubject)
						return Fail(ResponseCode.BadRequest, $"At most {MaxItemsPerSubject} items per subject");

					var missedRule = string.Equals(model.MissedRule, "Zero", StringComparison.OrdinalIgnoreCase) ? "Zero" : "Skip";
					if (!string.IsNullOrWhiteSpace(model.MissedRule)
						&& !string.Equals(model.MissedRule, "Skip", StringComparison.OrdinalIgnoreCase)
						&& !string.Equals(model.MissedRule, "Zero", StringComparison.OrdinalIgnoreCase))
						return Fail(ResponseCode.BadRequest, "MissedRule must be Skip or Zero");

					var existing = await LoadItemsAsync(model.ClassroomId, model.SubjectId, model.TermId);
					var existingIds = existing.Select(i => i.Id).ToHashSet();

					var clean = new List<(Guid? Id, string Type, string? Source, string Name, decimal? Fixed, bool IsExam, string Rule)>();
					foreach (var it in input)
					{
						var type = NormalizeType(it.ItemType);
						if (type == null) return Fail(ResponseCode.BadRequest, "ItemType must be Quiz, Assessment or Manual");
						var name = (it.Name ?? string.Empty).Trim();
						if (name.Length == 0) return Fail(ResponseCode.BadRequest, "Every item needs a name");
						var rule = NormalizeRule(it.AttemptRule);
						if (rule == null) return Fail(ResponseCode.BadRequest, "AttemptRule must be First, Highest or Latest");
						if (it.Id.HasValue && !existingIds.Contains(it.Id.Value))
							return Fail(ResponseCode.BadRequest, "One of the items does not belong to this subject and term");

						string? source = null;
						if (type == "Manual")
						{
							rule = "First";
						}
						else
						{
							source = it.SourceId?.Trim();
							if (string.IsNullOrEmpty(source))
								return Fail(ResponseCode.BadRequest, $"\"{name}\" needs a quiz code or assessment id");
							if (type == "Assessment")
							{
								if (!Guid.TryParse(source, out var aid))
									return Fail(ResponseCode.BadRequest, $"\"{name}\": the assessment id is not valid");
								source = aid.ToString("D").ToUpperInvariant();
								var found = (await _query.QueryAsync<int>("SELECT COUNT(*) FROM Assessments WHERE Id=@Id AND SchoolId=@S",
									new Dictionary<string, object> { { "Id", aid }, { "S", schoolId } })).FirstOrDefault();
								if (found == 0) return Fail(ResponseCode.BadRequest, $"\"{name}\": assessment not found in your school");
							}
							else
							{
								var found = (await _query.QueryAsync<int>("SELECT COUNT(*) FROM Quiz WHERE Code=@Code AND SchoolId=@S",
									new Dictionary<string, object> { { "Code", source }, { "S", schoolId } })).FirstOrDefault();
								if (found == 0) return Fail(ResponseCode.BadRequest, $"\"{name}\": quiz not found in your school");
							}
						}
						clean.Add((it.Id, type, source, Truncate(name, 200), it.IsExam ? null : it.FixedWeight, it.IsExam, rule));
					}

					if (clean.Count(c => c.IsExam) > 1)
						return Fail(ResponseCode.BadRequest, "Only one item can be the exam");
					var dup = clean.Where(c => c.Source != null).GroupBy(c => (c.Type, Source: c.Source!.ToUpperInvariant())).FirstOrDefault(g => g.Count() > 1);
					if (dup != null)
						return Fail(ResponseCode.BadRequest, "The same quiz or assessment is listed twice");

					var caItems = clean.Where(c => !c.IsExam).ToList();
					var fixedSum = caItems.Where(c => c.Fixed.HasValue).Sum(c => c.Fixed!.Value);
					var sharedCount = caItems.Count(c => !c.Fixed.HasValue);
					if (caItems.Count > 0)
					{
						if (fixedSum > 100m)
							return Fail(ResponseCode.BadRequest, $"The fixed percentages add up to {fixedSum}%, which is more than 100%");
						if (sharedCount > 0 && fixedSum >= 100m)
							return Fail(ResponseCode.BadRequest, "The fixed percentages already use 100%, so nothing is left for the other items to share");
						if (sharedCount == 0 && Math.Abs(fixedSum - 100m) > 0.01m)
							return Fail(ResponseCode.BadRequest, $"When every CA item has a fixed percentage they must add up to 100% (they add up to {fixedSum}%)");
					}

					var keepIds = clean.Where(c => c.Id.HasValue).Select(c => c.Id!.Value).ToHashSet();
					var removeIds = existingIds.Where(id => !keepIds.Contains(id)).ToList();

					using (var scope = _scopeFactory.Create("DbConnectionString"))
					{
						try
						{
							var updatedCfg = await scope.Connection.ExecuteAsync(
								"UPDATE ReportSubjectConfig SET MissedRule=@Rule, UpdatedBy=@UserId, UpdatedAt=GETUTCDATE() WHERE ClassroomId=@C AND SubjectId=@Sub AND TermId=@T",
								new { Rule = missedRule, UserId = userId, C = model.ClassroomId, Sub = model.SubjectId, T = model.TermId }, scope.Transaction);
							if (updatedCfg == 0)
								await scope.Connection.ExecuteAsync(
									"INSERT INTO ReportSubjectConfig (Id, SchoolId, ClassroomId, SubjectId, TermId, MissedRule, UpdatedBy) VALUES (NEWID(), @S, @C, @Sub, @T, @Rule, @UserId)",
									new { S = schoolId, C = model.ClassroomId, Sub = model.SubjectId, T = model.TermId, Rule = missedRule, UserId = userId }, scope.Transaction);

							if (removeIds.Count > 0)
							{
								await scope.Connection.ExecuteAsync($"DELETE FROM ReportScoreEntry WHERE ItemId IN ({GuidList(removeIds)})", transaction: scope.Transaction);
								await scope.Connection.ExecuteAsync($"UPDATE ReportScoreItem SET IsActive=0 WHERE Id IN ({GuidList(removeIds)})", transaction: scope.Transaction);
							}

							var order = 0;
							foreach (var c in clean)
							{
								order++;
								if (c.Id.HasValue)
									await scope.Connection.ExecuteAsync(
										@"UPDATE ReportScoreItem SET ItemType=@Type, SourceId=@Source, Name=@Name, FixedWeight=@Fixed, IsExam=@IsExam, AttemptRule=@Rule, DisplayOrder=@Order
										  WHERE Id=@Id AND SchoolId=@S",
										new { Id = c.Id.Value, c.Type, c.Source, c.Name, c.Fixed, c.IsExam, c.Rule, Order = order, S = schoolId }, scope.Transaction);
								else
									await scope.Connection.ExecuteAsync(
										@"INSERT INTO ReportScoreItem (Id, SchoolId, ClassroomId, SubjectId, TermId, ItemType, SourceId, Name, FixedWeight, IsExam, AttemptRule, DisplayOrder, CreatedBy)
										  VALUES (NEWID(), @S, @C, @Sub, @T, @Type, @Source, @Name, @Fixed, @IsExam, @Rule, @Order, @UserId)",
										new { S = schoolId, C = model.ClassroomId, Sub = model.SubjectId, T = model.TermId, c.Type, c.Source, c.Name, c.Fixed, c.IsExam, c.Rule, Order = order, UserId = userId }, scope.Transaction);
							}

							await scope.CommitAsync();
						}
						catch
						{
							try { await scope.RollbackAsync(); } catch { }
							throw;
						}
					}

					_logger.Information("ReportCard: {Count} score item(s) saved for class {ClassroomId}, subject {SubjectId}, term {TermId} by {UserId}",
						clean.Count, model.ClassroomId, model.SubjectId, model.TermId, userId);
					return Ok("Score items saved", await ItemsPayloadAsync(schoolId, model.ClassroomId, model.SubjectId, model.TermId));
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: error saving score items");
					return ErrorFail(ex, "An error occurred while saving the score items");
				}
			}
		}

		#endregion

		#region Computing, preview and generate

		private class StudentRow
		{
			public Guid Id { get; set; }
			public string Name { get; set; } = string.Empty;
		}

		private class AttemptRow
		{
			public string SourceId { get; set; } = string.Empty;
			public Guid StudentId { get; set; }
			public int AttemptNumber { get; set; }
			public decimal? Score { get; set; }
			public string Status { get; set; } = string.Empty;
			public bool IsOfficial { get; set; }
		}

		private class SavedEntryRow
		{
			public Guid ItemId { get; set; }
			public Guid StudentId { get; set; }
			public decimal? ScorePercent { get; set; }
			public string Source { get; set; } = "Auto";
			public bool Taken { get; set; }
		}

		private class EntryOut
		{
			public Guid ItemId { get; set; }
			public decimal? Score { get; set; }
			public decimal? Auto { get; set; }
			public string Source { get; set; } = "Auto";
			public bool Taken { get; set; }
			public bool Pending { get; set; }
		}

		private class SheetRow
		{
			public StudentRow Student { get; set; } = new();
			public List<EntryOut> Entries { get; set; } = new();
			public ReportScoring.Result Result { get; set; } = new();
		}

		private class Sheet
		{
			public List<ItemRow> Items { get; set; } = new();
			public string MissedRule { get; set; } = "Skip";
			public SettingsBundle Settings { get; set; } = new();
			public List<SheetRow> Rows { get; set; } = new();
		}

		private static ReportScoring.Item ToScoringItem(ItemRow i) => new() { Id = i.Id, FixedWeight = i.IsExam ? null : i.FixedWeight, IsExam = i.IsExam };

		private static readonly string[] CountedStatuses = { "Submitted", "PartiallyGraded", "FullyGraded" };

		private async Task<List<ItemRow>> LoadItemsAsync(Guid classroomId, Guid subjectId, Guid termId)
			=> (await _query.QueryAsync<ItemRow>(
				@"SELECT Id, ItemType, SourceId, Name, FixedWeight, IsExam, AttemptRule, DisplayOrder FROM ReportScoreItem
				  WHERE ClassroomId=@C AND SubjectId=@Sub AND TermId=@T AND IsActive=1 ORDER BY DisplayOrder, CreatedAt",
				new Dictionary<string, object> { { "C", classroomId }, { "Sub", subjectId }, { "T", termId } })).ToList();

		private async Task<string> LoadMissedRuleAsync(Guid classroomId, Guid subjectId, Guid termId)
			=> (await _query.QueryAsync<string>(
				"SELECT MissedRule FROM ReportSubjectConfig WHERE ClassroomId=@C AND SubjectId=@Sub AND TermId=@T",
				new Dictionary<string, object> { { "C", classroomId }, { "Sub", subjectId }, { "T", termId } })).FirstOrDefault() ?? "Skip";

		private async Task<List<StudentRow>> LoadStudentsAsync(Guid schoolId, Guid classroomId)
			=> (await _query.QueryAsync<StudentRow>(
				@"SELECT u.Id, LTRIM(RTRIM(u.FirstName + ' ' + u.LastName)) AS Name
				  FROM Users u JOIN StudentClassroom sc ON sc.StudentId = u.Id AND sc.ClassroomId = @C AND sc.IsActive = 1
				  WHERE u.SchoolId = @S AND u.RoleId = 0 AND u.IsActive = 1 ORDER BY u.LastName, u.FirstName",
				new Dictionary<string, object> { { "S", schoolId }, { "C", classroomId } })).ToList();

		/// <summary>Works out every student's score for every item, and the subject result, from the live attempts. Nothing is written.</summary>
		private async Task<Sheet> ComputeAsync(Guid schoolId, Guid classroomId, Guid subjectId, Guid termId)
		{
			var sheet = new Sheet
			{
				Items = await LoadItemsAsync(classroomId, subjectId, termId),
				MissedRule = await LoadMissedRuleAsync(classroomId, subjectId, termId),
				Settings = await LoadSettingsBundleAsync(schoolId)
			};
			var students = await LoadStudentsAsync(schoolId, classroomId);
			if (sheet.Items.Count == 0) return sheet;

			var p = new Dictionary<string, object> { { "S", schoolId }, { "C", classroomId } };
			var attempts = new List<AttemptRow>();

			var assessmentIds = sheet.Items.Where(i => i.ItemType == "Assessment" && Guid.TryParse(i.SourceId, out _)).Select(i => Guid.Parse(i.SourceId!)).Distinct().ToList();
			if (assessmentIds.Count > 0)
				attempts.AddRange(await _query.QueryAsync<AttemptRow>(
					$@"SELECT CONVERT(NVARCHAR(50), AssessmentId) AS SourceId, StudentId, AttemptNumber, FinalScorePercent AS Score, Status, IsOfficial
					   FROM AssessmentAttempt
					   WHERE SchoolId=@S AND AssessmentId IN ({GuidList(assessmentIds)}) AND Status IN ('Submitted','PartiallyGraded','FullyGraded')
					     AND StudentId IN (SELECT StudentId FROM StudentClassroom WHERE ClassroomId=@C AND IsActive=1)", p));

			var quizCodes = sheet.Items.Where(i => i.ItemType == "Quiz" && !string.IsNullOrEmpty(i.SourceId)).Select(i => i.SourceId!).Distinct().ToList();
			if (quizCodes.Count > 0)
				attempts.AddRange(await _query.QueryAsync<AttemptRow>(
					$@"SELECT QuizCode AS SourceId, StudentId, AttemptNumber, FinalScorePercent AS Score, Status, CAST(0 AS BIT) AS IsOfficial
					   FROM QuizAttempt
					   WHERE SchoolId=@S AND QuizCode IN ({string.Join(",", quizCodes.Select(c => "'" + c.Replace("'", "''") + "'"))}) AND Status IN ('Submitted','PartiallyGraded','FullyGraded')
					     AND StudentId IN (SELECT StudentId FROM StudentClassroom WHERE ClassroomId=@C AND IsActive=1)", p));

			var saved = (await _query.QueryAsync<SavedEntryRow>(
				$"SELECT ItemId, StudentId, ScorePercent, Source, Taken FROM ReportScoreEntry WHERE ItemId IN ({GuidList(sheet.Items.Select(i => i.Id))})",
				new Dictionary<string, object>())).ToList();
			var savedByKey = saved.ToDictionary(x => (x.ItemId, x.StudentId));

			var attemptsByKey = attempts.GroupBy(a => (a.SourceId.ToUpperInvariant(), a.StudentId)).ToDictionary(g => g.Key, g => g.ToList());
			var scoringItems = sheet.Items.Select(ToScoringItem).ToList();
			var bandsDesc = sheet.Settings.Bands.OrderByDescending(b => b.MinScore).Select(b => (b.Grade, b.MinScore)).ToList();
			var zero = string.Equals(sheet.MissedRule, "Zero", StringComparison.OrdinalIgnoreCase);

			foreach (var st in students)
			{
				var row = new SheetRow { Student = st };
				var entries = new Dictionary<Guid, ReportScoring.Entry>();
				foreach (var item in sheet.Items)
				{
					var o = new EntryOut { ItemId = item.Id };
					savedByKey.TryGetValue((item.Id, st.Id), out var s);

					if (item.ItemType == "Manual")
					{
						o.Source = "Manual";
						o.Taken = s != null && s.Taken && s.ScorePercent.HasValue;
						o.Score = o.Taken ? s!.ScorePercent : null;
					}
					else
					{
						attemptsByKey.TryGetValue(((item.SourceId ?? string.Empty).ToUpperInvariant(), st.Id), out var list);
						var pick = ReportScoring.PickAttempt(list ?? new List<AttemptRow>(), item.AttemptRule, a => a.AttemptNumber, a => a.Score, a => a.IsOfficial);
						if (pick != null)
						{
							o.Auto = pick.Score ?? 0m;
							o.Pending = string.Equals(pick.Status, "PartiallyGraded", StringComparison.OrdinalIgnoreCase);
						}
						if (s != null && string.Equals(s.Source, "Override", StringComparison.OrdinalIgnoreCase) && s.ScorePercent.HasValue)
						{
							o.Source = "Override"; o.Taken = true; o.Score = s.ScorePercent; o.Pending = false;
						}
						else
						{
							o.Source = "Auto"; o.Taken = pick != null; o.Score = o.Auto;
						}
					}
					row.Entries.Add(o);
					entries[item.Id] = new ReportScoring.Entry { Score = o.Score, Taken = o.Taken, Pending = o.Pending };
				}
				row.Result = ReportScoring.Compute(scoringItems, entries, zero, sheet.Settings.Settings.CaMaxMarks, sheet.Settings.Settings.ExamMaxMarks, bandsDesc);
				sheet.Rows.Add(row);
			}
			return sheet;
		}

		private static object SheetPayload(Sheet sheet, bool saved)
		{
			var ca = sheet.Items.Where(i => !i.IsExam).Select(ToScoringItem).ToList();
			var full = ReportScoring.Weights(ca, _ => true, false);
			return new
			{
				saved,
				missedRule = sheet.MissedRule,
				caMaxMarks = sheet.Settings.Settings.CaMaxMarks,
				examMaxMarks = sheet.Settings.Settings.ExamMaxMarks,
				items = sheet.Items.Select(i => new
				{
					id = i.Id, itemType = i.ItemType, name = i.Name, isExam = i.IsExam, attemptRule = i.AttemptRule,
					fixedWeight = i.FixedWeight, effectiveWeight = full.TryGetValue(i.Id, out var w) ? ReportScoring.Round(w) : (decimal?)null
				}),
				students = sheet.Rows.Select(r => new
				{
					studentId = r.Student.Id,
					name = r.Student.Name,
					entries = r.Entries.Select(e => new { itemId = e.ItemId, score = e.Score, autoScore = e.Auto, source = e.Source, taken = e.Taken, pendingGrading = e.Pending }),
					caPercent = r.Result.CaPercent,
					examPercent = r.Result.ExamPercent,
					caMarks = r.Result.CaMarks,
					examMarks = r.Result.ExamMarks,
					total = r.Result.Total,
					grade = r.Result.Grade,
					examMissed = r.Result.ExamMissed,
					missedItems = r.Result.MissedCount,
					hasPendingGrading = r.Result.HasPending
				})
			};
		}

		public async Task<BaseResponse> PreviewAsync(Guid classroomId, Guid subjectId, Guid termId, AuthenticatedUserClaims claims)
		{
			using (LogContext.PushProperty("RequestedBy", claims?.UserId))
			{
				try
				{
					var (fail, _, schoolId) = await GuardSubjectAsync(claims, classroomId, subjectId, termId);
					if (fail != null) return fail;
					var sheet = await ComputeAsync(schoolId, classroomId, subjectId, termId);
					if (sheet.Items.Count == 0)
						return Fail(ResponseCode.BadRequest, "Add at least one score item for this subject first");
					return Ok("Preview (nothing is saved until you generate)", SheetPayload(sheet, saved: false));
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: error building the preview");
					return ErrorFail(ex, "An error occurred while building the preview");
				}
			}
		}

		public async Task<BaseResponse> GenerateAsync(Guid classroomId, Guid subjectId, Guid termId, AuthenticatedUserClaims claims)
		{
			using (LogContext.PushProperty("RequestedBy", claims?.UserId))
			{
				try
				{
					var (fail, userId, schoolId) = await GuardSubjectAsync(claims, classroomId, subjectId, termId);
					if (fail != null) return fail;

					var frozen = (await _query.QueryAsync<int>(
						"SELECT COUNT(*) FROM ReportCard WHERE ClassroomId=@C AND TermId=@T AND Status IN ('PendingApproval','Approved','Published')",
						new Dictionary<string, object> { { "C", classroomId }, { "T", termId } })).FirstOrDefault();
					if (frozen > 0)
						return Fail(ResponseCode.Conflict, "Some report cards for this class and term are waiting for approval or already approved, so scores can no longer be regenerated");

					var sheet = await ComputeAsync(schoolId, classroomId, subjectId, termId);
					if (sheet.Items.Count == 0)
						return Fail(ResponseCode.BadRequest, "Add at least one score item for this subject first");

					var itemIds = sheet.Items.Select(i => i.Id).ToList();
					using (var scope = _scopeFactory.Create("DbConnectionString"))
					{
						try
						{
							// Auto entries are rewritten; manual entries and hand overrides stay (an override only has its system value refreshed).
							await scope.Connection.ExecuteAsync($"DELETE FROM ReportScoreEntry WHERE ItemId IN ({GuidList(itemIds)}) AND Source='Auto'", transaction: scope.Transaction);

							var autoRows = sheet.Rows.SelectMany(r => r.Entries.Where(e => e.Source == "Auto").Select(e => new
							{
								SchoolId = schoolId, e.ItemId, StudentId = r.Student.Id, ScorePercent = e.Score, AutoPercent = e.Auto,
								Taken = e.Taken, Pending = e.Pending, UserId = userId
							})).ToList();
							if (autoRows.Count > 0)
								await scope.Connection.ExecuteAsync(
									@"INSERT INTO ReportScoreEntry (Id, SchoolId, ItemId, StudentId, ScorePercent, AutoPercent, Source, Taken, PendingGrading, UpdatedBy)
									  VALUES (NEWID(), @SchoolId, @ItemId, @StudentId, @ScorePercent, @AutoPercent, 'Auto', @Taken, @Pending, @UserId)", autoRows, scope.Transaction);

							var overrides = sheet.Rows.SelectMany(r => r.Entries.Where(e => e.Source == "Override").Select(e => new { e.ItemId, StudentId = r.Student.Id, e.Auto })).ToList();
							if (overrides.Count > 0)
								await scope.Connection.ExecuteAsync(
									"UPDATE ReportScoreEntry SET AutoPercent=@Auto WHERE ItemId=@ItemId AND StudentId=@StudentId", overrides, scope.Transaction);

							await scope.Connection.ExecuteAsync(
								"DELETE FROM ReportSubjectResult WHERE ClassroomId=@C AND SubjectId=@Sub AND TermId=@T",
								new { C = classroomId, Sub = subjectId, T = termId }, scope.Transaction);
							var results = sheet.Rows.Select(r => new
							{
								SchoolId = schoolId, ClassroomId = classroomId, SubjectId = subjectId, TermId = termId, StudentId = r.Student.Id,
								r.Result.CaPercent, r.Result.ExamPercent, r.Result.CaMarks, r.Result.ExamMarks, TotalMarks = r.Result.Total, r.Result.Grade,
								r.Result.ExamMissed, HasPending = r.Result.HasPending, UserId = userId
							}).ToList();
							if (results.Count > 0)
								await scope.Connection.ExecuteAsync(
									@"INSERT INTO ReportSubjectResult (Id, SchoolId, ClassroomId, SubjectId, TermId, StudentId, CaPercent, ExamPercent, CaMarks, ExamMarks, TotalMarks, Grade, ExamMissed, HasPending, GeneratedBy)
									  VALUES (NEWID(), @SchoolId, @ClassroomId, @SubjectId, @TermId, @StudentId, @CaPercent, @ExamPercent, @CaMarks, @ExamMarks, @TotalMarks, @Grade, @ExamMissed, @HasPending, @UserId)",
									results, scope.Transaction);

							await scope.CommitAsync();
						}
						catch
						{
							try { await scope.RollbackAsync(); } catch { }
							throw;
						}
					}

					_logger.Information("ReportCard: generated {Students} result(s) for class {ClassroomId}, subject {SubjectId}, term {TermId} by {UserId}",
						sheet.Rows.Count, classroomId, subjectId, termId, userId);
					return Ok("Scores generated and saved", SheetPayload(sheet, saved: true));
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: error generating scores");
					return ErrorFail(ex, "An error occurred while generating the scores");
				}
			}
		}

		public async Task<BaseResponse> GetSheetAsync(Guid classroomId, Guid subjectId, Guid termId, AuthenticatedUserClaims claims)
		{
			using (LogContext.PushProperty("RequestedBy", claims?.UserId))
			{
				try
				{
					var (fail, _, schoolId) = await GuardSubjectAsync(claims, classroomId, subjectId, termId);
					if (fail != null) return fail;

					// The saved view: the last generated results next to the saved entries (manual scores show here before the next generate).
					var sheet = await ComputeAsync(schoolId, classroomId, subjectId, termId);
					var savedResults = (await _query.QueryAsync<SavedResultRow>(
						@"SELECT StudentId, CaPercent, ExamPercent, CaMarks, ExamMarks, TotalMarks, Grade, ExamMissed, HasPending, GeneratedAt
						  FROM ReportSubjectResult WHERE ClassroomId=@C AND SubjectId=@Sub AND TermId=@T",
						new Dictionary<string, object> { { "C", classroomId }, { "Sub", subjectId }, { "T", termId } })).ToDictionary(r => r.StudentId);

					foreach (var r in sheet.Rows)
					{
						if (savedResults.TryGetValue(r.Student.Id, out var sr))
							r.Result = new ReportScoring.Result
							{
								CaPercent = sr.CaPercent, ExamPercent = sr.ExamPercent, CaMarks = sr.CaMarks, ExamMarks = sr.ExamMarks,
								Total = sr.TotalMarks, Grade = sr.Grade, ExamMissed = sr.ExamMissed, HasPending = sr.HasPending
							};
						else
							r.Result = new ReportScoring.Result();
					}
					return Ok("Saved results", SheetPayload(sheet, saved: true));
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: error reading the saved results");
					return ErrorFail(ex, "An error occurred while reading the saved results");
				}
			}
		}

		private class SavedResultRow
		{
			public Guid StudentId { get; set; }
			public decimal? CaPercent { get; set; }
			public decimal? ExamPercent { get; set; }
			public decimal? CaMarks { get; set; }
			public decimal? ExamMarks { get; set; }
			public decimal? TotalMarks { get; set; }
			public string? Grade { get; set; }
			public bool ExamMissed { get; set; }
			public bool HasPending { get; set; }
		}

		public async Task<BaseResponse> SetManualScoreAsync(ManualScoreViewModel model, AuthenticatedUserClaims claims)
		{
			using (LogContext.PushProperty("RequestedBy", claims?.UserId))
			{
				try
				{
					if (!TryCaller(claims, out var userId, out var schoolId, out var role))
						return Fail(ResponseCode.Unauthorized, "Invalid user context");
					if (model is null || model.ItemId == Guid.Empty || model.StudentId == Guid.Empty)
						return Fail(ResponseCode.BadRequest, "An item and a student are required");

					var item = (await _query.QueryAsync<ScoreItemScope>(
						"SELECT ClassroomId, SubjectId, TermId, ItemType FROM ReportScoreItem WHERE Id=@Id AND SchoolId=@S AND IsActive=1",
						new Dictionary<string, object> { { "Id", model.ItemId }, { "S", schoolId } })).FirstOrDefault();
					if (item is null) return Fail(ResponseCode.NotFound, "Score item not found");

					var (fail, _, _) = await GuardSubjectAsync(claims, item.ClassroomId, item.SubjectId, item.TermId);
					if (fail != null) return fail;

					var frozen = (await _query.QueryAsync<int>(
						"SELECT COUNT(*) FROM ReportCard WHERE StudentId=@St AND TermId=@T AND Status IN ('PendingApproval','Approved','Published')",
						new Dictionary<string, object> { { "St", model.StudentId }, { "T", item.TermId } })).FirstOrDefault();
					if (frozen > 0)
						return Fail(ResponseCode.Conflict, "This student's report card is waiting for approval or already approved");

					var inClass = (await _query.QueryAsync<int>(
						"SELECT COUNT(*) FROM StudentClassroom WHERE StudentId=@St AND ClassroomId=@C AND IsActive=1",
						new Dictionary<string, object> { { "St", model.StudentId }, { "C", item.ClassroomId } })).FirstOrDefault();
					if (inClass == 0) return Fail(ResponseCode.BadRequest, "That student is not in this class");

					var isManual = item.ItemType == "Manual";
					using (var scope = _scopeFactory.Create("DbConnectionString"))
					{
						try
						{
							if (model.ScorePercent == null)
							{
								// Clear: a manual score goes back to "not taken"; an override goes back to the system value on the next generate.
								await scope.Connection.ExecuteAsync(
									"DELETE FROM ReportScoreEntry WHERE ItemId=@ItemId AND StudentId=@St AND Source IN ('Manual','Override')",
									new { model.ItemId, St = model.StudentId }, scope.Transaction);
							}
							else
							{
								var source = isManual ? "Manual" : "Override";
								var updated = await scope.Connection.ExecuteAsync(
									@"UPDATE ReportScoreEntry SET ScorePercent=@Score, Source=@Source, Taken=1, PendingGrading=0, UpdatedBy=@UserId, UpdatedAt=GETUTCDATE()
									  WHERE ItemId=@ItemId AND StudentId=@St",
									new { Score = model.ScorePercent, Source = source, UserId = userId, model.ItemId, St = model.StudentId }, scope.Transaction);
								if (updated == 0)
									await scope.Connection.ExecuteAsync(
										@"INSERT INTO ReportScoreEntry (Id, SchoolId, ItemId, StudentId, ScorePercent, Source, Taken, PendingGrading, UpdatedBy)
										  VALUES (NEWID(), @S, @ItemId, @St, @Score, @Source, 1, 0, @UserId)",
										new { S = schoolId, model.ItemId, St = model.StudentId, Score = model.ScorePercent, Source = source, UserId = userId }, scope.Transaction);
							}
							await scope.CommitAsync();
						}
						catch
						{
							try { await scope.RollbackAsync(); } catch { }
							throw;
						}
					}

					_logger.Information("ReportCard: score {Action} for item {ItemId}, student {StudentId} by {UserId}",
						model.ScorePercent == null ? "cleared" : "set", model.ItemId, model.StudentId, userId);
					return Ok(model.ScorePercent == null ? "Score cleared. Generate to refresh the results." : "Score saved. Generate to refresh the results.",
						new { itemId = model.ItemId, studentId = model.StudentId, scorePercent = model.ScorePercent });
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: error saving a manual score");
					return ErrorFail(ex, "An error occurred while saving the score");
				}
			}
		}

		private class ScoreItemScope
		{
			public Guid ClassroomId { get; set; }
			public Guid SubjectId { get; set; }
			public Guid TermId { get; set; }
			public string ItemType { get; set; } = string.Empty;
		}

		#endregion

		#region Access and helpers

		/// <summary>
		/// Checks the caller, that the class, subject and term belong to the school and are linked, and that the caller may work on
		/// this subject: head teacher / administrators always; a class teacher only for their own class; a subject teacher only for
		/// a subject they actually teach (TeacherSubject). Subject teachers pick CA items for their own subject but still cannot
		/// touch class-level cards (GuardClassAsync) — they know which quiz/assessment belongs in their subject's CA; the class
		/// teacher or admin does not necessarily know that for every subject.
		/// </summary>
		private async Task<(BaseResponse? Fail, Guid UserId, Guid SchoolId)> GuardSubjectAsync(AuthenticatedUserClaims? claims, Guid classroomId, Guid subjectId, Guid termId)
		{
			if (!TryCaller(claims, out var userId, out var schoolId, out var role))
				return (Fail(ResponseCode.Unauthorized, "Invalid user context"), Guid.Empty, Guid.Empty);
			if (!AllStaff.Contains(role) && !string.Equals(role, "SubjectTeacher", StringComparison.OrdinalIgnoreCase))
				return (Fail(ResponseCode.Forbidden, "Only staff can work on report cards"), userId, schoolId);
			if (classroomId == Guid.Empty || subjectId == Guid.Empty || termId == Guid.Empty)
				return (Fail(ResponseCode.BadRequest, "Class, subject and term are required"), userId, schoolId);

			var p = new Dictionary<string, object> { { "S", schoolId }, { "C", classroomId }, { "Sub", subjectId }, { "T", termId } };
			var ok = (await _query.QueryAsync<int>(
				@"SELECT CASE WHEN EXISTS (SELECT 1 FROM Classroom WHERE Id=@C AND SchoolId=@S AND IsActive=1)
				              AND EXISTS (SELECT 1 FROM ClassroomSubject WHERE ClassroomId=@C AND SubjectId=@Sub AND SchoolId=@S AND IsActive=1)
				              AND EXISTS (SELECT 1 FROM AcademicTerm WHERE Id=@T AND SchoolId=@S AND IsActive=1) THEN 1 ELSE 0 END", p)).FirstOrDefault();
			if (ok == 0)
				return (Fail(ResponseCode.NotFound, "Class, subject or term not found for your school, or the subject is not taught in this class"), userId, schoolId);

			if (role is "HeadTeacher" or "Administrator" or "SuperAdministrator")
				return (null, userId, schoolId);

			var up = new Dictionary<string, object> { { "U", userId }, { "S", schoolId }, { "C", classroomId }, { "Sub", subjectId } };

			if (string.Equals(role, "SubjectTeacher", StringComparison.OrdinalIgnoreCase))
			{
				var teachesSubject = (await _query.QueryAsync<int>(
					"SELECT COUNT(*) FROM TeacherSubject WHERE TeacherId=@U AND SubjectId=@Sub AND SchoolId=@S AND IsActive=1", up)).FirstOrDefault();
				if (teachesSubject == 0)
					return (Fail(ResponseCode.Forbidden, "Only a teacher of this subject can work on its score items"), userId, schoolId);
				return (null, userId, schoolId);
			}

			var allowed = (await _query.QueryAsync<int>(
				"SELECT COUNT(*) FROM ClassroomTeacher WHERE TeacherId=@U AND ClassroomId=@C AND SchoolId=@S AND IsActive=1", up)).FirstOrDefault();
			if (allowed == 0)
				return (Fail(ResponseCode.Forbidden, "Only this class's teacher, the head teacher or an administrator can work on its report cards"), userId, schoolId);
			return (null, userId, schoolId);
		}

		/// <summary>Term (default) | CA. Anything else also falls back to Term.</summary>
		private static string NormalizeCardType(string? t) => string.Equals(t, "CA", StringComparison.OrdinalIgnoreCase) ? "CA" : "Term";

		private static string? NormalizeType(string? t) => (t ?? string.Empty).Trim().ToLowerInvariant() switch
		{
			"quiz" => "Quiz", "assessment" => "Assessment", "manual" => "Manual", _ => null
		};

		private static string? NormalizeRule(string? r) => string.IsNullOrWhiteSpace(r) ? "First" : r.Trim().ToLowerInvariant() switch
		{
			"first" => "First", "highest" => "Highest", "latest" => "Latest", _ => null
		};

		private static bool TryCaller(AuthenticatedUserClaims? claims, out Guid userId, out Guid schoolId, out string role)
		{
			userId = schoolId = Guid.Empty;
			role = claims?.Role ?? string.Empty;
			return Guid.TryParse(claims?.UserId, out userId) && Guid.TryParse(claims?.SchoolId, out schoolId)
				&& userId != Guid.Empty && schoolId != Guid.Empty;
		}

		private static string GuidList(IEnumerable<Guid> ids)
		{
			var list = ids.Select(g => $"'{g:D}'").ToList();
			return list.Count == 0 ? $"'{Guid.Empty:D}'" : string.Join(",", list);
		}

		private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

		private static BaseResponse Ok(string message, object? data)
			=> new BaseResponse { ResponseCode = ResponseCode.successful, ResponseMessage = message, Status = "successful", Data = data! };

		private static readonly bool ShowErrorDetails =
			!string.Equals(Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"), "Production", StringComparison.OrdinalIgnoreCase)
			|| string.Equals(Environment.GetEnvironmentVariable("ReportCard__ShowErrorDetails"), "true", StringComparison.OrdinalIgnoreCase);

		private static BaseResponse ErrorFail(Exception ex, string message)
			=> Fail(ResponseCode.ErrorOccured, ShowErrorDetails ? message + " [" + ex.GetType().Name + ": " + ex.Message + "]" : message);

		private static BaseResponse Fail(string code, string message)
			=> new BaseResponse { ResponseCode = code, ResponseMessage = message, Status = "failed" };

		#endregion
	}
}
