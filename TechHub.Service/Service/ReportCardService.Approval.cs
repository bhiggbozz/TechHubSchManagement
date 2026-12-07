using Dapper;
using Serilog.Context;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using TechHub.Core;
using TechHub.Core.Model;
using TechHub.Core.ViewModel.ReportCardModels;

namespace TechHub.Service.Service
{
	/// <summary>
	/// Draft -> PendingApproval (class teacher submits) -> Approved (head teacher, or an admin with ManageReportCards; the card is
	/// frozen as a snapshot) -> Published (families can see it). An approver can send a card back to Draft with a note but can never change a score.
	/// The frozen snapshot is also the data the frontend prints from.
	/// </summary>
	public partial class ReportCardService
	{
		private static readonly TimeSpan ClientErrorWindow = TimeSpan.FromHours(1);
		private const int ClientErrorsPerWindow = 20;
		private static readonly ConcurrentDictionary<Guid, (DateTime WindowStart, int Count)> ClientErrorCounts = new();

		private class SchoolInfoRow
		{
			public string? SchoolName { get; set; }
			public string? LogoUrl { get; set; }
			public string? Address { get; set; }
		}

		private class PriorBehaviourCardRow
		{
			public Guid Id { get; set; }
			public string TermName { get; set; } = string.Empty;
		}

		/// <summary>The same student's most recent Approved/Published card from an earlier term (by date, not necessarily the immediately-prior one), for pre-filling behaviour ratings. Null when there's nothing to carry over.</summary>
		private async Task<object?> LoadPreviousTermBehaviourAsync(Guid studentId, Guid schoolId, Guid currentCardId, Guid currentTermId)
		{
			var prior = (await _query.QueryAsync<PriorBehaviourCardRow>(
				@"SELECT TOP 1 c.Id, t.Name AS TermName
				  FROM ReportCard c JOIN AcademicTerm t ON t.Id = c.TermId
				  WHERE c.StudentId=@StudentId AND c.SchoolId=@SchoolId AND c.Id<>@CurrentCardId
				    AND c.Status IN ('Approved','Published')
				    AND t.StartDate < (SELECT StartDate FROM AcademicTerm WHERE Id=@CurrentTermId)
				  ORDER BY t.StartDate DESC",
				new Dictionary<string, object> { { "StudentId", studentId }, { "SchoolId", schoolId }, { "CurrentCardId", currentCardId }, { "CurrentTermId", currentTermId } }))
				.FirstOrDefault();
			if (prior is null) return null;

			var items = (await _query.QueryAsync<BehaviourRow>(
				"SELECT ItemName, Rating, Comment FROM ReportCardBehaviour WHERE CardId=@Id",
				new Dictionary<string, object> { { "Id", prior.Id } })).ToList();

			return new
			{
				termName = prior.TermName,
				items = items.Select(b => new { item = b.ItemName, rating = b.Rating, comment = b.Comment })
			};
		}

		/// <summary>Everything a card shows (live data). Approval stores this as the frozen snapshot.</summary>
		private async Task<object> CardPayloadAsync(CardRow card, Guid schoolId)
		{
			var subjects = (await _query.QueryAsync<SubjectResultRow>(
				@"SELECT sj.Subject AS SubjectName, r.CaMarks, r.ExamMarks, r.TotalMarks, r.Grade, r.ExamMissed, r.HasPending
				  FROM ReportSubjectResult r JOIN Subjects sj ON sj.Id = r.SubjectId
				  WHERE r.StudentId=@St AND r.TermId=@T AND r.ClassroomId=@C ORDER BY sj.Subject",
				new Dictionary<string, object> { { "St", card.StudentId }, { "T", card.TermId }, { "C", card.ClassroomId } })).ToList();
			var saved = (await _query.QueryAsync<BehaviourRow>(
				"SELECT ItemName, Rating, Comment FROM ReportCardBehaviour WHERE CardId=@Id",
				new Dictionary<string, object> { { "Id", card.Id } })).ToDictionary(b => b.ItemName, StringComparer.OrdinalIgnoreCase);
			var settings = await LoadSettingsBundleAsync(schoolId);
			var school = (await _query.QueryAsync<SchoolInfoRow>(
				"SELECT SchoolName, LogoUrl, Address FROM School WHERE Id=@S",
				new Dictionary<string, object> { { "S", schoolId } })).FirstOrDefault() ?? new SchoolInfoRow();
			var isCa = card.CardType == "CA";
			var previousTermBehaviour = isCa ? null : await LoadPreviousTermBehaviourAsync(card.StudentId, schoolId, card.Id, card.TermId);

			return new
			{
				cardId = card.Id, cardType = card.CardType, status = card.Status, reviewNote = card.ReviewNote,
				previousTermBehaviour,
				school = new { name = school.SchoolName, logoUrl = school.LogoUrl, address = school.Address },
				templateKey = isCa ? settings.Settings.CaTemplateKey : settings.Settings.TemplateKey,
				templateOptions = isCa ? settings.Settings.CaTemplateOptions : settings.Settings.TemplateOptions,
				additionalInfo = settings.Settings.DefaultAdditionalInfo,
				studentId = card.StudentId, studentName = card.StudentName,
				classroomId = card.ClassroomId, className = card.ClassName, termId = card.TermId, termName = card.TermName, sessionName = card.SessionName,
				averageScore = card.AverageScore,
				classPosition = card.ClassPosition, classSize = card.ClassSize, showPosition = card.ShowPosition,
				attendance = new { present = card.AttendancePresent, total = card.AttendanceTotal },
				classTeacherRemark = isCa ? null : card.ClassTeacherRemark, headTeacherRemark = isCa ? null : card.HeadTeacherRemark,
				ratingMax = settings.Settings.RatingMax,
				gradeBands = settings.Bands.Select(b => new { grade = b.Grade, minScore = b.MinScore, maxScore = b.MaxScore, meaning = b.Meaning }),
				subjects = subjects.Select(s => new
				{
					subject = s.SubjectName, caMarks = s.CaMarks,
					examMarks = isCa ? 0m : s.ExamMarks, total = isCa ? s.CaMarks : s.TotalMarks, grade = isCa ? null : s.Grade,
					examMissed = s.ExamMissed, hasPendingGrading = s.HasPending
				}),
				behaviour = isCa ? Enumerable.Empty<object>() : settings.Behaviour.Select(name =>
				{
					saved.TryGetValue(name, out var b);
					return (object)new { item = name, rating = b?.Rating, comment = b?.Comment };
				})
			};
		}

		#region Submit, approve, reject, publish

		public async Task<BaseResponse> SubmitCardAsync(Guid cardId, AuthenticatedUserClaims claims)
		{
			using (LogContext.PushProperty("RequestedBy", claims?.UserId))
			{
				try
				{
					if (!TryCaller(claims, out var userId, out var schoolId, out _))
						return Fail(ResponseCode.Unauthorized, "Invalid user context");
					var card = await LoadCardAsync(cardId, schoolId);
					if (card is null) return Fail(ResponseCode.NotFound, "Report card not found");
					var (fail, _, _) = await GuardClassAsync(claims, card.ClassroomId);
					if (fail != null) return fail;

					if (card.Status != "Draft")
						return Fail(ResponseCode.Conflict, "Only a draft report card can be sent for approval");
					if (card.CardType != "CA" && string.IsNullOrWhiteSpace(card.ClassTeacherRemark))
						return Fail(ResponseCode.BadRequest, "Write the class teacher's remark before sending the report card for approval");

					var counts = (await _query.QueryAsync<SubmitCheckRow>(
						@"SELECT COUNT(*) AS Subjects, ISNULL(SUM(CASE WHEN HasPending = 1 THEN 1 ELSE 0 END), 0) AS Pending
						  FROM ReportSubjectResult WHERE StudentId=@St AND TermId=@T AND ClassroomId=@C",
						new Dictionary<string, object> { { "St", card.StudentId }, { "T", card.TermId }, { "C", card.ClassroomId } })).First();
					if (counts.Subjects == 0)
						return Fail(ResponseCode.BadRequest, "No subject results have been generated for this student yet");
					if (counts.Pending > 0)
						return Fail(ResponseCode.BadRequest, $"{counts.Pending} subject(s) still have attempts waiting for manual grading. Grade them (or type the score) and generate again first");

					var changed = await UpdateStatusAsync(
						"UPDATE ReportCard SET Status='PendingApproval', SubmittedAt=GETUTCDATE(), SubmittedBy=@UserId, ReviewNote=NULL, UpdatedAt=GETUTCDATE() WHERE Id=@Id AND Status='Draft'",
						new { UserId = userId, Id = cardId });
					if (changed != 1) return Fail(ResponseCode.Conflict, "The report card changed while you were sending it. Reload and try again");

					_logger.Information("ReportCard: card {CardId} sent for approval by {UserId}", cardId, userId);
					return await GetCardAsync(cardId, claims);
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: error sending a card for approval");
					return ErrorFail(ex, "An error occurred while sending the report card for approval");
				}
			}
		}

		private class SubmitCheckRow
		{
			public int Subjects { get; set; }
			public int Pending { get; set; }
		}

		/// <summary>Head teacher always; SuperAdministrator always; an Administrator needs ManageReportCards.</summary>
		private async Task<(BaseResponse? Fail, Guid UserId, Guid SchoolId, string Role)> GuardApproverAsync(AuthenticatedUserClaims? claims)
		{
			if (!TryCaller(claims, out var userId, out var schoolId, out var role))
				return (Fail(ResponseCode.Unauthorized, "Invalid user context"), Guid.Empty, Guid.Empty, string.Empty);
			if (role == "HeadTeacher") return (null, userId, schoolId, role);
			if (role is "Administrator" or "SuperAdministrator")
			{
				var denied = await CheckCanManageSettingsAsync(userId, schoolId, role);
				return (denied, userId, schoolId, role);
			}
			return (Fail(ResponseCode.Forbidden, "Only the head teacher or an administrator can approve report cards"), userId, schoolId, role);
		}

		public async Task<BaseResponse> ApproveCardAsync(Guid cardId, ApproveCardViewModel model, AuthenticatedUserClaims claims)
		{
			using (LogContext.PushProperty("RequestedBy", claims?.UserId))
			{
				try
				{
					var (fail, userId, schoolId, _) = await GuardApproverAsync(claims);
					if (fail != null) return fail;
					var card = await LoadCardAsync(cardId, schoolId);
					if (card is null) return Fail(ResponseCode.NotFound, "Report card not found");
					if (card.Status != "PendingApproval")
						return Fail(ResponseCode.Conflict, "Only a report card that was sent for approval can be approved");

					var remark = model?.HeadTeacherRemark?.Trim();
					if (remark != null && remark.Length > 1000)
						return Fail(ResponseCode.BadRequest, "The remark can be at most 1000 characters");
					if (remark != null) card.HeadTeacherRemark = remark.Length == 0 ? null : remark;
					card.Status = "Approved";

					// The card as it is right now, frozen. Scores cannot change after this point. A fresh verification token is minted on every (re-)approval, tied 1:1 with this snapshot.
					var snapshot = JsonSerializer.Serialize(await CardPayloadAsync(card, schoolId));
					var verificationToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
					var changed = await UpdateStatusAsync(
						@"UPDATE ReportCard SET Status='Approved', HeadTeacherRemark=@Remark, ApprovedBy=@UserId, ApprovedAt=GETUTCDATE(), SnapshotJson=@Snapshot, VerificationToken=@Token, ReviewNote=NULL, UpdatedAt=GETUTCDATE()
						  WHERE Id=@Id AND Status='PendingApproval'",
						new { Remark = card.HeadTeacherRemark, UserId = userId, Snapshot = snapshot, Token = verificationToken, Id = cardId });
					if (changed != 1) return Fail(ResponseCode.Conflict, "The report card changed while you were approving it. Reload and try again");

					_logger.Information("ReportCard: card {CardId} approved by {UserId}", cardId, userId);
					return await GetCardAsync(cardId, claims);
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: error approving a card");
					return ErrorFail(ex, "An error occurred while approving the report card");
				}
			}
		}

		public async Task<BaseResponse> RejectCardAsync(Guid cardId, RejectCardViewModel model, AuthenticatedUserClaims claims)
		{
			using (LogContext.PushProperty("RequestedBy", claims?.UserId))
			{
				try
				{
					var (fail, userId, schoolId, _) = await GuardApproverAsync(claims);
					if (fail != null) return fail;
					var card = await LoadCardAsync(cardId, schoolId);
					if (card is null) return Fail(ResponseCode.NotFound, "Report card not found");
					if (card.Status != "PendingApproval")
						return Fail(ResponseCode.Conflict, "Only a report card that was sent for approval can be sent back");

					var reason = model?.Reason?.Trim();
					if (string.IsNullOrEmpty(reason))
						return Fail(ResponseCode.BadRequest, "Say what needs to change, so the class teacher knows");
					if (reason.Length > 500)
						return Fail(ResponseCode.BadRequest, "The note can be at most 500 characters");

					var changed = await UpdateStatusAsync(
						"UPDATE ReportCard SET Status='Draft', ReviewNote=@Reason, UpdatedAt=GETUTCDATE() WHERE Id=@Id AND Status='PendingApproval'",
						new { Reason = reason, Id = cardId });
					if (changed != 1) return Fail(ResponseCode.Conflict, "The report card changed while you were sending it back. Reload and try again");

					_logger.Information("ReportCard: card {CardId} sent back by {UserId}", cardId, userId);
					return await GetCardAsync(cardId, claims);
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: error sending a card back");
					return ErrorFail(ex, "An error occurred while sending the report card back");
				}
			}
		}

		public async Task<BaseResponse> PublishClassAsync(Guid classroomId, Guid termId, string? cardType, AuthenticatedUserClaims claims)
		{
			using (LogContext.PushProperty("RequestedBy", claims?.UserId))
			{
				try
				{
					var (fail, userId, schoolId, _) = await GuardApproverAsync(claims);
					if (fail != null) return fail;
					var type = NormalizeCardType(cardType);
					var exists = (await _query.QueryAsync<int>(
						"SELECT COUNT(*) FROM Classroom WHERE Id=@C AND SchoolId=@S AND IsActive=1",
						new Dictionary<string, object> { { "C", classroomId }, { "S", schoolId } })).FirstOrDefault();
					if (exists == 0) return Fail(ResponseCode.NotFound, "Class not found");

					var changed = await UpdateStatusAsync(
						"UPDATE ReportCard SET Status='Published', PublishedAt=GETUTCDATE(), PublishedBy=@UserId, UpdatedAt=GETUTCDATE() WHERE ClassroomId=@C AND TermId=@T AND SchoolId=@S AND CardType=@CardType AND Status='Approved'",
						new { UserId = userId, C = classroomId, T = termId, S = schoolId, CardType = type });
					var waiting = (await _query.QueryAsync<int>(
						"SELECT COUNT(*) FROM ReportCard WHERE ClassroomId=@C AND TermId=@T AND SchoolId=@S AND CardType=@CardType AND Status IN ('Draft','PendingApproval')",
						new Dictionary<string, object> { { "C", classroomId }, { "T", termId }, { "S", schoolId }, { "CardType", type } })).FirstOrDefault();

					_logger.Information("ReportCard: {Count} {CardType} card(s) published for class {ClassroomId}, term {TermId} by {UserId}", changed, type, classroomId, termId, userId);
					return Ok(changed == 0 ? "No approved report cards were waiting to be published" : $"{changed} report card(s) published",
						new { classroomId, termId, cardType = type, published = changed, stillNotApproved = waiting });
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: error publishing a class");
					return ErrorFail(ex, "An error occurred while publishing the report cards");
				}
			}
		}

		private async Task<int> UpdateStatusAsync(string sql, object args)
		{
			using var scope = _scopeFactory.Create("DbConnectionString");
			try
			{
				var n = await scope.Connection.ExecuteAsync(sql, args, scope.Transaction);
				await scope.CommitAsync();
				return n;
			}
			catch
			{
				try { await scope.RollbackAsync(); } catch { }
				throw;
			}
		}

		#endregion

		#region Frozen card data: print, student and parent views

		private class FrozenRow
		{
			public Guid Id { get; set; }
			public Guid StudentId { get; set; }
			public Guid ClassroomId { get; set; }
			public Guid TermId { get; set; }
			public string Status { get; set; } = string.Empty;
			public bool ShowPosition { get; set; }
			public string? SnapshotJson { get; set; }
			public DateTime? PublishedAt { get; set; }
			public DateTime? ApprovedAt { get; set; }
			public string? VerificationToken { get; set; }
			public string? ApprovedByName { get; set; }
		}

		private class ClassPrintMetaRow
		{
			public string ClassName { get; set; } = string.Empty;
			public string TermName { get; set; } = string.Empty;
			public string? SessionName { get; set; }
		}

		private class VerifyRow
		{
			public Guid Id { get; set; }
			public string Status { get; set; } = string.Empty;
			public string? VerificationToken { get; set; }
			public DateTime? ApprovedAt { get; set; }
			public string StudentName { get; set; } = string.Empty;
			public string ClassName { get; set; } = string.Empty;
			public string TermName { get; set; } = string.Empty;
			public string? SchoolName { get; set; }
			public string? ApprovedByName { get; set; }
			public string CardType { get; set; } = "Term";
		}

		private class FamilyCardRow
		{
			public Guid CardId { get; set; }
			public Guid TermId { get; set; }
			public string TermName { get; set; } = string.Empty;
			public string? SessionName { get; set; }
			public string ClassName { get; set; } = string.Empty;
			public decimal? AverageScore { get; set; }
			public DateTime? PublishedAt { get; set; }
			public string CardType { get; set; } = "Term";
		}

		/// <summary>The saved snapshot flattened with its live status/dates. Minus reviewNote (not for printing); plus verificationToken and approvedByName for the QR code. Position is removed unless the class teacher chose to show it.</summary>
		private static object FrozenPayload(FrozenRow row)
		{
			var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(row.SnapshotJson ?? "{}") ?? new Dictionary<string, JsonElement>();
			var card = new Dictionary<string, object?>();
			foreach (var kv in dict) card[kv.Key] = kv.Value;
			card.Remove("reviewNote");
			card["cardId"] = row.Id;
			card["status"] = row.Status;
			card["showPosition"] = row.ShowPosition;
			card["approvedAt"] = row.ApprovedAt.HasValue ? DateTime.SpecifyKind(row.ApprovedAt.Value, DateTimeKind.Utc) : (DateTime?)null;
			card["publishedAt"] = row.PublishedAt.HasValue ? DateTime.SpecifyKind(row.PublishedAt.Value, DateTimeKind.Utc) : (DateTime?)null;
			card["verificationToken"] = row.VerificationToken;
			card["approvedByName"] = row.ApprovedByName;
			if (!row.ShowPosition)
			{
				card["classPosition"] = null;
				card["classSize"] = null;
			}
			return card;
		}

		private async Task<FrozenRow?> LoadFrozenAsync(Guid cardId, Guid schoolId)
			=> (await _query.QueryAsync<FrozenRow>(
				@"SELECT c.Id, c.StudentId, c.ClassroomId, c.TermId, c.Status, c.ShowPosition, c.SnapshotJson, c.PublishedAt, c.ApprovedAt, c.VerificationToken,
				         LTRIM(RTRIM(au.FirstName + ' ' + au.LastName)) AS ApprovedByName
				  FROM ReportCard c LEFT JOIN Users au ON au.Id = c.ApprovedBy
				  WHERE c.Id=@Id AND c.SchoolId=@S",
				new Dictionary<string, object> { { "Id", cardId }, { "S", schoolId } })).FirstOrDefault();

		private async Task<bool> IsParentOfAsync(Guid parentId, Guid studentId, Guid schoolId)
			=> (await _query.QueryAsync<int>(
				"SELECT COUNT(*) FROM StudentParent WHERE ParentId=@P AND StudentId=@St AND SchoolId=@S AND IsActive=1",
				new Dictionary<string, object> { { "P", parentId }, { "St", studentId }, { "S", schoolId } })).FirstOrDefault() > 0;

		private async Task<List<FamilyCardRow>> PublishedCardsOfAsync(Guid studentId, Guid schoolId)
			=> (await _query.QueryAsync<FamilyCardRow>(
				@"SELECT c.Id AS CardId, c.TermId, t.Name AS TermName, s.Name AS SessionName, cl.Name AS ClassName, c.AverageScore, c.PublishedAt, c.CardType
				  FROM ReportCard c
				  JOIN AcademicTerm t ON t.Id = c.TermId
				  JOIN Classroom cl ON cl.Id = c.ClassroomId
				  LEFT JOIN AcademicSession s ON s.Id = c.SessionId
				  WHERE c.StudentId=@St AND c.SchoolId=@S AND c.Status='Published' ORDER BY t.StartDate DESC",
				new Dictionary<string, object> { { "St", studentId }, { "S", schoolId } })).ToList();

		private static object FamilyList(List<FamilyCardRow> rows) => rows.Select(r => new
		{
			cardId = r.CardId, cardType = r.CardType, termId = r.TermId, termName = r.TermName, sessionName = r.SessionName, className = r.ClassName,
			status = "Published", averageScore = r.AverageScore,
			publishedAt = r.PublishedAt.HasValue ? DateTime.SpecifyKind(r.PublishedAt.Value, DateTimeKind.Utc) : (DateTime?)null
		});

		public async Task<BaseResponse> MyCardsAsync(AuthenticatedUserClaims claims)
		{
			using (LogContext.PushProperty("RequestedBy", claims?.UserId))
			{
				try
				{
					if (!TryCaller(claims, out var userId, out var schoolId, out var role))
						return Fail(ResponseCode.Unauthorized, "Invalid user context");
					if (role != "Student") return Fail(ResponseCode.Forbidden, "Only a student can list their own report cards");
					var rows = await PublishedCardsOfAsync(userId, schoolId);
					return Ok($"{rows.Count} report card(s)", FamilyList(rows));
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: error listing a student's cards");
					return ErrorFail(ex, "An error occurred while listing your report cards");
				}
			}
		}

		public async Task<BaseResponse> ChildCardsAsync(Guid studentId, AuthenticatedUserClaims claims)
		{
			using (LogContext.PushProperty("RequestedBy", claims?.UserId))
			{
				try
				{
					if (!TryCaller(claims, out var userId, out var schoolId, out var role))
						return Fail(ResponseCode.Unauthorized, "Invalid user context");
					if (role != "Parent") return Fail(ResponseCode.Forbidden, "Only a parent can list their child's report cards");
					if (!await IsParentOfAsync(userId, studentId, schoolId))
						return Fail(ResponseCode.Forbidden, "This student is not linked to your account");
					var rows = await PublishedCardsOfAsync(studentId, schoolId);
					return Ok($"{rows.Count} report card(s)", FamilyList(rows));
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: error listing a child's cards");
					return ErrorFail(ex, "An error occurred while listing the report cards");
				}
			}
		}

		public async Task<BaseResponse> GetFrozenCardAsync(Guid cardId, AuthenticatedUserClaims claims)
		{
			using (LogContext.PushProperty("RequestedBy", claims?.UserId))
			{
				try
				{
					if (!TryCaller(claims, out var userId, out var schoolId, out var role))
						return Fail(ResponseCode.Unauthorized, "Invalid user context");
					var row = await LoadFrozenAsync(cardId, schoolId);
					if (row is null) return Fail(ResponseCode.NotFound, "Report card not found");

					if (role == "Student")
					{
						if (row.StudentId != userId || row.Status != "Published") return Fail(ResponseCode.NotFound, "Report card not found");
					}
					else if (role == "Parent")
					{
						if (row.Status != "Published" || !await IsParentOfAsync(userId, row.StudentId, schoolId))
							return Fail(ResponseCode.NotFound, "Report card not found");
					}
					else
					{
						var (fail, _, _) = await GuardClassAsync(claims, row.ClassroomId);
						if (fail != null) return fail;
						if (row.Status != "Approved" && row.Status != "Published")
							return Fail(ResponseCode.Conflict, "This report card is not approved yet. Use GET cards/{id} to see the working copy");
					}
					if (string.IsNullOrEmpty(row.SnapshotJson))
						return Fail(ResponseCode.Conflict, "This report card has no saved copy");

					return Ok("Report card", FrozenPayload(row));
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: error reading the frozen card");
					return ErrorFail(ex, "An error occurred while reading the report card");
				}
			}
		}

		public async Task<BaseResponse> ClassPrintAsync(Guid classroomId, Guid termId, string? cardType, int page, int pageSize, AuthenticatedUserClaims claims)
		{
			using (LogContext.PushProperty("RequestedBy", claims?.UserId))
			{
				try
				{
					var (fail, _, schoolId) = await GuardClassAsync(claims, classroomId);
					if (fail != null) return fail;
					var type = NormalizeCardType(cardType);
					page = Math.Max(1, page);
					pageSize = Math.Clamp(pageSize <= 0 ? 10 : pageSize, 1, 20);

					var p = new Dictionary<string, object> { { "C", classroomId }, { "T", termId }, { "S", schoolId }, { "CardType", type }, { "Skip", (page - 1) * pageSize }, { "Take", pageSize } };
					var total = (await _query.QueryAsync<int>(
						"SELECT COUNT(*) FROM ReportCard WHERE ClassroomId=@C AND TermId=@T AND SchoolId=@S AND CardType=@CardType AND Status IN ('Approved','Published') AND SnapshotJson IS NOT NULL", p)).FirstOrDefault();
					var meta = (await _query.QueryAsync<ClassPrintMetaRow>(
						@"SELECT cl.Name AS ClassName, t.Name AS TermName, se.Name AS SessionName
						  FROM Classroom cl CROSS JOIN AcademicTerm t LEFT JOIN AcademicSession se ON se.Id = t.SessionId
						  WHERE cl.Id=@C AND t.Id=@T", p)).FirstOrDefault();
					var rows = (await _query.QueryAsync<FrozenRow>(
						@"SELECT c.Id, c.StudentId, c.ClassroomId, c.TermId, c.Status, c.ShowPosition, c.SnapshotJson, c.PublishedAt, c.ApprovedAt, c.VerificationToken,
						         LTRIM(RTRIM(au.FirstName + ' ' + au.LastName)) AS ApprovedByName
						  FROM ReportCard c JOIN Users u ON u.Id = c.StudentId LEFT JOIN Users au ON au.Id = c.ApprovedBy
						  WHERE c.ClassroomId=@C AND c.TermId=@T AND c.SchoolId=@S AND c.CardType=@CardType AND c.Status IN ('Approved','Published') AND c.SnapshotJson IS NOT NULL
						  ORDER BY u.LastName, u.FirstName OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY", p)).ToList();

					return Ok($"{rows.Count} of {total} report card(s)", new
					{
						classroomId, cardType = type, className = meta?.ClassName, termName = meta?.TermName, sessionName = meta?.SessionName,
						page, pageSize, total, totalPages = (int)Math.Ceiling(total / (double)pageSize),
						cards = rows.Select(FrozenPayload)
					});
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: error reading the class print data");
					return ErrorFail(ex, "An error occurred while reading the report cards for printing");
				}
			}
		}

		/// <summary>Public, no auth, no tenant header: a QR scan from a bare phone camera. Confirms authenticity only — never scores, grades or remarks, and a wrong/tampered/expired token gets the same generic message as "not found" so nothing about the failure leaks.</summary>
		public async Task<BaseResponse> VerifyCardAsync(Guid cardId, string? token)
		{
			try
			{
				const string genericMessage = "This report card could not be verified.";
				if (string.IsNullOrWhiteSpace(token))
					return Ok("Report card verification", new { valid = false, message = genericMessage });

				var row = (await _query.QueryAsync<VerifyRow>(
					@"SELECT c.Id, c.Status, c.VerificationToken, c.ApprovedAt, c.CardType,
					         LTRIM(RTRIM(su.FirstName + ' ' + su.LastName)) AS StudentName, cl.Name AS ClassName, t.Name AS TermName,
					         sc.SchoolName, LTRIM(RTRIM(au.FirstName + ' ' + au.LastName)) AS ApprovedByName
					  FROM ReportCard c
					  JOIN Users su ON su.Id = c.StudentId
					  JOIN Classroom cl ON cl.Id = c.ClassroomId
					  JOIN AcademicTerm t ON t.Id = c.TermId
					  JOIN School sc ON sc.Id = c.SchoolId
					  LEFT JOIN Users au ON au.Id = c.ApprovedBy
					  WHERE c.Id=@Id", new Dictionary<string, object> { { "Id", cardId } })).FirstOrDefault();

				var ok = row != null
					&& !string.IsNullOrEmpty(row.VerificationToken)
					&& string.Equals(row.VerificationToken, token, StringComparison.Ordinal)
					&& (row.Status == "Approved" || row.Status == "Published");
				if (!ok || row is null)
					return Ok("Report card verification", new { valid = false, message = genericMessage });

				return Ok("Report card verification", new
				{
					valid = true, cardType = row.CardType, studentName = row.StudentName, className = row.ClassName, termName = row.TermName,
					schoolName = row.SchoolName, status = row.Status, approvedByName = row.ApprovedByName,
					approvedAt = row.ApprovedAt.HasValue ? DateTime.SpecifyKind(row.ApprovedAt.Value, DateTimeKind.Utc) : (DateTime?)null
				});
			}
			catch (Exception ex)
			{
				_logger.Error(ex, "ReportCard: error verifying a card");
				return Ok("Report card verification", new { valid = false, message = "This report card could not be verified." });
			}
		}

		#endregion

		#region Frontend error report

		/// <summary>The frontend reports a failed render/print here so it lands in ApplicationLogs next to the server's own errors. Capped per user.</summary>
		public Task<BaseResponse> ReportClientErrorAsync(ClientErrorViewModel model, AuthenticatedUserClaims claims)
		{
			if (!TryCaller(claims, out var userId, out var schoolId, out var role))
				return Task.FromResult(Fail(ResponseCode.Unauthorized, "Invalid user context"));
			if (model is null || string.IsNullOrWhiteSpace(model.Message))
				return Task.FromResult(Fail(ResponseCode.BadRequest, "An error message is required"));

			var now = DateTime.UtcNow;
			var entry = ClientErrorCounts.AddOrUpdate(userId, _ => (now, 1),
				(_, old) => now - old.WindowStart > ClientErrorWindow ? (now, 1) : (old.WindowStart, old.Count + 1));
			if (entry.Count > ClientErrorsPerWindow)
				return Task.FromResult(Ok("Too many error reports; this one was not saved", new { saved = false }));

			using (LogContext.PushProperty("SchoolId", schoolId))
			using (LogContext.PushProperty("UserId", userId))
			using (LogContext.PushProperty("Role", role))
			using (LogContext.PushProperty("CardId", model.CardId))
			using (LogContext.PushProperty("TemplateKey", Truncate(model.TemplateKey ?? string.Empty, 50)))
			using (LogContext.PushProperty("Step", Truncate(model.Step ?? model.Context ?? string.Empty, 60)))
			using (LogContext.PushProperty("Device", Truncate(model.Device ?? string.Empty, 300)))
			using (LogContext.PushProperty("Stack", Truncate(model.Stack ?? string.Empty, 2000)))
			using (LogContext.PushProperty("Source", "ReportCardFrontend"))
			{
				_logger.Error("ReportCard frontend error at {Step}: {ClientMessage}", Truncate(model.Step ?? model.Context ?? "unknown", 60), Truncate(model.Message.Trim(), 1000));
			}
			return Task.FromResult(Ok("Error report saved", new { saved = true }));
		}

		#endregion
	}
}
