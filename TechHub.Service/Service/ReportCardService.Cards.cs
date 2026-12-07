using Dapper;
using Serilog.Context;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TechHub.Core;
using TechHub.Core.Model;
using TechHub.Core.ViewModel.ReportCardModels;

namespace TechHub.Service.Service
{
	/// <summary>The class-level part: the queued build of every student's card, and the class teacher's behaviour ratings and remark.</summary>
	public partial class ReportCardService
	{
		/// <summary>A queued or running build older than this is treated as dead, so a crashed job never blocks a new one.</summary>
		private static readonly TimeSpan StaleJobAge = TimeSpan.FromMinutes(30);

		#region Queued class build

		private class JobRow
		{
			public Guid Id { get; set; }
			public Guid SchoolId { get; set; }
			public Guid ClassroomId { get; set; }
			public Guid TermId { get; set; }
			public string JobType { get; set; } = string.Empty;
			public string Status { get; set; } = string.Empty;
			public int Total { get; set; }
			public int Done { get; set; }
			public string? Error { get; set; }
			public DateTime CreatedAt { get; set; }
			public DateTime? StartedAt { get; set; }
			public DateTime? FinishedAt { get; set; }
			public string CardType { get; set; } = "Term";
		}

		private static object JobPayload(JobRow j) => new
		{
			jobId = j.Id, classroomId = j.ClassroomId, termId = j.TermId, status = j.Status, total = j.Total, done = j.Done,
			error = j.Error, createdAt = DateTime.SpecifyKind(j.CreatedAt, DateTimeKind.Utc),
			finishedAt = j.FinishedAt.HasValue ? DateTime.SpecifyKind(j.FinishedAt.Value, DateTimeKind.Utc) : (DateTime?)null
		};

		public async Task<BaseResponse> StartBuildAsync(BuildCardsViewModel model, AuthenticatedUserClaims claims)
		{
			using (LogContext.PushProperty("RequestedBy", claims?.UserId))
			{
				try
				{
					if (model is null) return Fail(ResponseCode.BadRequest, "A class and a term are required");
					var (fail, userId, schoolId) = await GuardClassAsync(claims, model.ClassroomId);
					if (fail != null) return fail;

					var cardType = NormalizeCardType(model.CardType);
					if (cardType == "CA")
					{
						var settings = await LoadSettingsBundleAsync(schoolId);
						if (!settings.Settings.CaEnabled)
							return Fail(ResponseCode.BadRequest, "CA report cards aren't enabled for this school.");
					}

					var termOk = (await _query.QueryAsync<int>(
						"SELECT COUNT(*) FROM AcademicTerm WHERE Id=@T AND SchoolId=@S AND IsActive=1",
						new Dictionary<string, object> { { "T", model.TermId }, { "S", schoolId } })).FirstOrDefault();
					if (termOk == 0) return Fail(ResponseCode.NotFound, "Term not found");

					// One live build per class, term and type: pressing the button twice returns the first job.
					var running = (await _query.QueryAsync<JobRow>(
						@"SELECT TOP 1 Id, SchoolId, ClassroomId, TermId, JobType, Status, Total, Done, Error, CreatedAt, StartedAt, FinishedAt, CardType FROM ReportJob
						  WHERE ClassroomId=@C AND TermId=@T AND JobType='BuildCards' AND CardType=@CardType AND Status IN ('Queued','Running') AND CreatedAt > @Since ORDER BY CreatedAt DESC",
						new Dictionary<string, object> { { "C", model.ClassroomId }, { "T", model.TermId }, { "CardType", cardType }, { "Since", DateTime.UtcNow - StaleJobAge } })).FirstOrDefault();
					if (running != null)
						return Ok("A build is already in progress for this class and term", JobPayload(running));

					var students = (await LoadStudentsAsync(schoolId, model.ClassroomId)).Count;
					var jobId = Guid.NewGuid();
					using (var scope = _scopeFactory.Create("DbConnectionString"))
					{
						try
						{
							await scope.Connection.ExecuteAsync(
								"INSERT INTO ReportJob (Id, SchoolId, ClassroomId, TermId, JobType, Status, Total, CardType, CreatedBy) VALUES (@Id, @S, @C, @T, 'BuildCards', 'Queued', @Total, @CardType, @UserId)",
								new { Id = jobId, S = schoolId, C = model.ClassroomId, T = model.TermId, Total = students, CardType = cardType, UserId = userId }, scope.Transaction);
							await scope.CommitAsync();
						}
						catch
						{
							try { await scope.RollbackAsync(); } catch { }
							throw;
						}
					}

					// Enqueue after the row is committed, so the worker can always find it.
					_jobs.EnqueueReportCardBuild(jobId);

					_logger.Information("ReportCard: build queued {JobId} for class {ClassroomId}, term {TermId} by {UserId}", jobId, model.ClassroomId, model.TermId, userId);
					var job = (await LoadJobAsync(jobId, schoolId))!;
					return Ok("Building the report cards. Check the job for progress.", JobPayload(job));
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: error queueing a build");
					return ErrorFail(ex, "An error occurred while starting the build");
				}
			}
		}

		/// <summary>The job row; pass the school to scope it to the caller's school, or null for the worker, which has no caller.</summary>
		private async Task<JobRow?> LoadJobAsync(Guid jobId, Guid? schoolId)
		{
			const string select = "SELECT Id, SchoolId, ClassroomId, TermId, JobType, Status, Total, Done, Error, CreatedAt, StartedAt, FinishedAt, CardType FROM ReportJob WHERE Id=@Id";
			if (schoolId.HasValue)
				return (await _query.QueryAsync<JobRow>(select + " AND SchoolId=@S",
					new Dictionary<string, object> { { "Id", jobId }, { "S", schoolId.Value } })).FirstOrDefault();
			return (await _query.QueryAsync<JobRow>(select, new Dictionary<string, object> { { "Id", jobId } })).FirstOrDefault();
		}

		public async Task<BaseResponse> GetJobAsync(Guid jobId, AuthenticatedUserClaims claims)
		{
			try
			{
				if (!TryCaller(claims, out _, out var schoolId, out var role))
					return Fail(ResponseCode.Unauthorized, "Invalid user context");
				if (!AllStaff.Contains(role))
					return Fail(ResponseCode.Forbidden, "Only staff can view build progress");
				var job = await LoadJobAsync(jobId, schoolId);
				return job == null ? Fail(ResponseCode.NotFound, "Job not found") : Ok("Build progress", JobPayload(job));
			}
			catch (Exception ex)
			{
				_logger.Error(ex, "ReportCard: error reading a job");
				return ErrorFail(ex, "An error occurred while reading the job");
			}
		}

		public async Task RunBuildJobAsync(Guid jobId)
		{
			var job = await LoadJobAsync(jobId, null);
			if (job is null)
			{
				_logger.Warning("ReportCard: build job {JobId} not found", jobId);
				return;
			}

			using (LogContext.PushProperty("SchoolId", job.SchoolId))
			using (LogContext.PushProperty("JobId", jobId))
			{
				try
				{
					await SetJobAsync(jobId, "Running", startedNow: true);
					var cards = await BuildClassAsync(job);
					await SetJobAsync(jobId, "Done", done: cards, finishedNow: true);
					_logger.Information("ReportCard: build {JobId} finished, {Cards} card(s) for class {ClassroomId}, term {TermId}", jobId, cards, job.ClassroomId, job.TermId);
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: build {JobId} failed for class {ClassroomId}, term {TermId}", jobId, job.ClassroomId, job.TermId);
					try { await SetJobAsync(jobId, "Failed", error: Truncate(ex.GetType().Name + ": " + ex.Message, 2000), finishedNow: true); } catch { }
					throw; // let Hangfire retry
				}
			}
		}

		private async Task SetJobAsync(Guid jobId, string status, int? done = null, string? error = null, bool startedNow = false, bool finishedNow = false)
		{
			using var scope = _scopeFactory.Create("DbConnectionString");
			try
			{
				await scope.Connection.ExecuteAsync(
					@"UPDATE ReportJob SET Status=@Status, Done=ISNULL(@Done, Done), Error=@Error,
					         StartedAt=CASE WHEN @StartedNow=1 THEN GETUTCDATE() ELSE StartedAt END,
					         FinishedAt=CASE WHEN @FinishedNow=1 THEN GETUTCDATE() ELSE FinishedAt END
					  WHERE Id=@Id",
					new { Id = jobId, Status = status, Done = done, Error = error, StartedNow = startedNow, FinishedNow = finishedNow }, scope.Transaction);
				await scope.CommitAsync();
			}
			catch
			{
				try { await scope.RollbackAsync(); } catch { }
				throw;
			}
		}

		private class TermRow
		{
			public Guid SessionId { get; set; }
			public DateTime StartDate { get; set; }
			public DateTime EndDate { get; set; }
		}

		private class AverageRow
		{
			public Guid StudentId { get; set; }
			public decimal Average { get; set; }
		}

		private class AttendanceRow
		{
			public Guid StudentId { get; set; }
			public int Present { get; set; }
		}

		private class ExistingCardRow
		{
			public Guid Id { get; set; }
			public Guid StudentId { get; set; }
			public string Status { get; set; } = string.Empty;
		}

		/// <summary>Creates or refreshes a card for every student in the class: average of the generated subject totals, class position and attendance. Approved cards are left alone.</summary>
		private async Task<int> BuildClassAsync(JobRow job)
		{
			var students = await LoadStudentsAsync(job.SchoolId, job.ClassroomId);
			var term = (await _query.QueryAsync<TermRow>(
				"SELECT SessionId, StartDate, EndDate FROM AcademicTerm WHERE Id=@T AND SchoolId=@S",
				new Dictionary<string, object> { { "T", job.TermId }, { "S", job.SchoolId } })).FirstOrDefault()
				?? throw new InvalidOperationException("Term not found");

			// A CA card averages each subject's CA mark only (no exam yet exists at this point in the term); a term card averages the combined total.
			var averageColumn = job.CardType == "CA" ? "CaMarks" : "TotalMarks";
			var averages = (await _query.QueryAsync<AverageRow>(
				$@"SELECT StudentId, AVG({averageColumn}) AS Average FROM ReportSubjectResult
				  WHERE ClassroomId=@C AND TermId=@T AND {averageColumn} IS NOT NULL GROUP BY StudentId",
				new Dictionary<string, object> { { "C", job.ClassroomId }, { "T", job.TermId } })).ToDictionary(a => a.StudentId, a => ReportScoring.Round(a.Average));

			// Attendance: closed class-register sessions in the term, and how many the student was present for. Optional: a failure leaves it blank.
			int? attendanceTotal = null;
			var presentByStudent = new Dictionary<Guid, int>();
			try
			{
				var ap = new Dictionary<string, object> { { "C", job.ClassroomId }, { "S", job.SchoolId }, { "From", term.StartDate.Date }, { "To", term.EndDate.Date.AddDays(1) } };
				attendanceTotal = (await _query.QueryAsync<int>(
					@"SELECT COUNT(*) FROM AttendanceSession WHERE ClassroomId=@C AND SchoolId=@S AND AttendanceType=0 AND Status=1 AND IsActive=1
					  AND TRY_CONVERT(DATETIME2, StartedAt) >= @From AND TRY_CONVERT(DATETIME2, StartedAt) < @To", ap)).FirstOrDefault();
				presentByStudent = (await _query.QueryAsync<AttendanceRow>(
					@"SELECT r.StudentId, COUNT(*) AS Present FROM AttendanceRecord r
					  JOIN AttendanceSession s ON s.Id = r.SessionId
					  WHERE s.ClassroomId=@C AND s.SchoolId=@S AND s.AttendanceType=0 AND s.Status=1 AND s.IsActive=1 AND r.IsActive=1 AND r.IsPresent=1
					    AND TRY_CONVERT(DATETIME2, s.StartedAt) >= @From AND TRY_CONVERT(DATETIME2, s.StartedAt) < @To
					  GROUP BY r.StudentId", ap)).ToDictionary(a => a.StudentId, a => a.Present);
			}
			catch (Exception ex)
			{
				attendanceTotal = null;
				_logger.Warning(ex, "ReportCard: attendance could not be read for class {ClassroomId}; cards are built without it", job.ClassroomId);
			}

			var existing = (await _query.QueryAsync<ExistingCardRow>(
				"SELECT Id, StudentId, Status FROM ReportCard WHERE ClassroomId=@C AND TermId=@T AND CardType=@CardType",
				new Dictionary<string, object> { { "C", job.ClassroomId }, { "T", job.TermId }, { "CardType", job.CardType } })).ToDictionary(c => c.StudentId);

			// Standard competition ranking: equal averages share a position (1, 2, 2, 4).
			var ranked = averages.OrderByDescending(a => a.Value).ToList();
			var positions = new Dictionary<Guid, int>();
			for (var i = 0; i < ranked.Count; i++)
				positions[ranked[i].Key] = i > 0 && ranked[i].Value == ranked[i - 1].Value ? positions[ranked[i - 1].Key] : i + 1;

			var built = 0;
			using var scope = _scopeFactory.Create("DbConnectionString");
			try
			{
				foreach (var st in students)
				{
					if (existing.TryGetValue(st.Id, out var card) && (card.Status == "PendingApproval" || card.Status == "Approved" || card.Status == "Published"))
						continue;

					averages.TryGetValue(st.Id, out var avg);
					var hasAvg = averages.ContainsKey(st.Id);
					var args = new
					{
						S = job.SchoolId, C = job.ClassroomId, St = st.Id, T = job.TermId, Session = (Guid?)term.SessionId,
						Avg = hasAvg ? avg : (decimal?)null,
						Pos = positions.TryGetValue(st.Id, out var pos) ? pos : (int?)null,
						Size = hasAvg ? ranked.Count : (int?)null,
						Present = attendanceTotal.HasValue ? presentByStudent.GetValueOrDefault(st.Id) : (int?)null,
						Total = attendanceTotal,
						CardType = job.CardType
					};

					var updated = await scope.Connection.ExecuteAsync(
						@"UPDATE ReportCard SET AverageScore=@Avg, ClassPosition=@Pos, ClassSize=@Size, AttendancePresent=@Present, AttendanceTotal=@Total,
						         SessionId=@Session, UpdatedAt=GETUTCDATE()
						  WHERE StudentId=@St AND TermId=@T AND CardType=@CardType", args, scope.Transaction);
					if (updated == 0)
						await scope.Connection.ExecuteAsync(
							@"INSERT INTO ReportCard (Id, SchoolId, ClassroomId, StudentId, SessionId, TermId, AverageScore, ClassPosition, ClassSize, AttendancePresent, AttendanceTotal, CardType)
							  VALUES (NEWID(), @S, @C, @St, @Session, @T, @Avg, @Pos, @Size, @Present, @Total, @CardType)", args, scope.Transaction);
					built++;
				}
				await scope.CommitAsync();
			}
			catch
			{
				try { await scope.RollbackAsync(); } catch { }
				throw;
			}
			return built;
		}

		#endregion

		#region Cards

		private class CardListRow
		{
			public Guid StudentId { get; set; }
			public string Name { get; set; } = string.Empty;
			public Guid? CardId { get; set; }
			public string? Status { get; set; }
			public decimal? AverageScore { get; set; }
			public int? ClassPosition { get; set; }
			public int? ClassSize { get; set; }
			public bool? ShowPosition { get; set; }
			public int Subjects { get; set; }
			public int PendingGrading { get; set; }
			public bool HasRemark { get; set; }
		}

		public async Task<BaseResponse> ListCardsAsync(Guid classroomId, Guid termId, string? cardType, AuthenticatedUserClaims claims)
		{
			using (LogContext.PushProperty("RequestedBy", claims?.UserId))
			{
				try
				{
					var (fail, _, schoolId) = await GuardClassAsync(claims, classroomId);
					if (fail != null) return fail;
					var type = NormalizeCardType(cardType);

					var rows = (await _query.QueryAsync<CardListRow>(
						@"SELECT u.Id AS StudentId, LTRIM(RTRIM(u.FirstName + ' ' + u.LastName)) AS Name,
						         c.Id AS CardId, c.Status, c.AverageScore, c.ClassPosition, c.ClassSize, c.ShowPosition,
						         (SELECT COUNT(*) FROM ReportSubjectResult r WHERE r.StudentId = u.Id AND r.TermId = @T AND r.ClassroomId = @C) AS Subjects,
						         (SELECT COUNT(*) FROM ReportSubjectResult r WHERE r.StudentId = u.Id AND r.TermId = @T AND r.ClassroomId = @C AND r.HasPending = 1) AS PendingGrading,
						         CAST(CASE WHEN c.ClassTeacherRemark IS NULL OR c.ClassTeacherRemark = '' THEN 0 ELSE 1 END AS BIT) AS HasRemark
						  FROM Users u
						  JOIN StudentClassroom sc ON sc.StudentId = u.Id AND sc.ClassroomId = @C AND sc.IsActive = 1
						  LEFT JOIN ReportCard c ON c.StudentId = u.Id AND c.TermId = @T AND c.CardType = @CardType
						  WHERE u.SchoolId = @S AND u.RoleId = 0 AND u.IsActive = 1 ORDER BY u.LastName, u.FirstName",
						new Dictionary<string, object> { { "S", schoolId }, { "C", classroomId }, { "T", termId }, { "CardType", type } })).ToList();

					return Ok($"{rows.Count} student(s)", rows.Select(r => new
					{
						studentId = r.StudentId, name = r.Name, cardId = r.CardId, cardType = type, status = r.Status ?? "NotBuilt",
						averageScore = r.AverageScore, classPosition = r.ClassPosition, classSize = r.ClassSize,
						showPosition = r.ShowPosition ?? false, subjectsGenerated = r.Subjects, subjectsPendingGrading = r.PendingGrading,
						hasRemark = r.HasRemark
					}));
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: error listing cards");
					return ErrorFail(ex, "An error occurred while listing the report cards");
				}
			}
		}

		private class CardRow
		{
			public Guid Id { get; set; }
			public Guid SchoolId { get; set; }
			public Guid ClassroomId { get; set; }
			public Guid StudentId { get; set; }
			public Guid? SessionId { get; set; }
			public Guid TermId { get; set; }
			public string Status { get; set; } = "Draft";
			public bool ShowPosition { get; set; }
			public int? ClassPosition { get; set; }
			public int? ClassSize { get; set; }
			public decimal? AverageScore { get; set; }
			public int? AttendancePresent { get; set; }
			public int? AttendanceTotal { get; set; }
			public string? ClassTeacherRemark { get; set; }
			public string? HeadTeacherRemark { get; set; }
			public string? ReviewNote { get; set; }
			public DateTime? PublishedAt { get; set; }
			public string StudentName { get; set; } = string.Empty;
			public string ClassName { get; set; } = string.Empty;
			public string TermName { get; set; } = string.Empty;
			public string? SessionName { get; set; }
			public string CardType { get; set; } = "Term";
		}

		private class SubjectResultRow
		{
			public string SubjectName { get; set; } = string.Empty;
			public decimal? CaMarks { get; set; }
			public decimal? ExamMarks { get; set; }
			public decimal? TotalMarks { get; set; }
			public string? Grade { get; set; }
			public bool ExamMissed { get; set; }
			public bool HasPending { get; set; }
		}

		private class BehaviourRow
		{
			public string ItemName { get; set; } = string.Empty;
			public int? Rating { get; set; }
			public string? Comment { get; set; }
		}

		private async Task<CardRow?> LoadCardAsync(Guid cardId, Guid schoolId)
			=> (await _query.QueryAsync<CardRow>(
				@"SELECT c.Id, c.SchoolId, c.ClassroomId, c.StudentId, c.SessionId, c.TermId, c.Status, c.ShowPosition, c.ClassPosition, c.ClassSize,
				         c.AverageScore, c.AttendancePresent, c.AttendanceTotal, c.ClassTeacherRemark, c.HeadTeacherRemark, c.ReviewNote, c.PublishedAt, c.CardType,
				         LTRIM(RTRIM(u.FirstName + ' ' + u.LastName)) AS StudentName, cl.Name AS ClassName, t.Name AS TermName, s.Name AS SessionName
				  FROM ReportCard c
				  JOIN Users u ON u.Id = c.StudentId
				  JOIN Classroom cl ON cl.Id = c.ClassroomId
				  JOIN AcademicTerm t ON t.Id = c.TermId
				  LEFT JOIN AcademicSession s ON s.Id = c.SessionId
				  WHERE c.Id = @Id AND c.SchoolId = @S",
				new Dictionary<string, object> { { "Id", cardId }, { "S", schoolId } })).FirstOrDefault();

		public async Task<BaseResponse> GetCardAsync(Guid cardId, AuthenticatedUserClaims claims)
		{
			using (LogContext.PushProperty("RequestedBy", claims?.UserId))
			{
				try
				{
					if (!TryCaller(claims, out _, out var schoolId, out _))
						return Fail(ResponseCode.Unauthorized, "Invalid user context");
					var card = await LoadCardAsync(cardId, schoolId);
					if (card is null) return Fail(ResponseCode.NotFound, "Report card not found");

					var (fail, _, _) = await GuardClassAsync(claims, card.ClassroomId);
					if (fail != null) return fail;

					return Ok("Report card", await CardPayloadAsync(card, schoolId));
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: error reading a card");
					return ErrorFail(ex, "An error occurred while reading the report card");
				}
			}
		}

		public async Task<BaseResponse> SaveCardAsync(Guid cardId, SaveCardViewModel model, AuthenticatedUserClaims claims)
		{
			using (LogContext.PushProperty("RequestedBy", claims?.UserId))
			{
				try
				{
					if (model is null) return Fail(ResponseCode.BadRequest, "Nothing to save");
					if (!TryCaller(claims, out var userId, out var schoolId, out _))
						return Fail(ResponseCode.Unauthorized, "Invalid user context");
					var card = await LoadCardAsync(cardId, schoolId);
					if (card is null) return Fail(ResponseCode.NotFound, "Report card not found");

					var (fail, _, _) = await GuardClassAsync(claims, card.ClassroomId);
					if (fail != null) return fail;
					if (card.Status != "Draft")
						return Fail(ResponseCode.Conflict, card.Status == "PendingApproval" ? "This report card is waiting for approval. Ask the approver to send it back before editing." : "This report card is already approved and can no longer be edited");

					var settings = await LoadSettingsBundleAsync(schoolId);
					var canonical = settings.Behaviour.ToDictionary(b => b, b => b, StringComparer.OrdinalIgnoreCase);
					var ratings = new List<(string Item, int? Rating, string? Comment)>();
					foreach (var b in model.Behaviour ?? new List<BehaviourRatingInput>())
					{
						if (!canonical.TryGetValue((b.ItemName ?? string.Empty).Trim(), out var name))
							return Fail(ResponseCode.BadRequest, $"\"{b.ItemName}\" is not one of the behaviour items");
						if (b.Rating.HasValue && (b.Rating < 1 || b.Rating > settings.Settings.RatingMax))
							return Fail(ResponseCode.BadRequest, $"A rating must be between 1 and {settings.Settings.RatingMax}");
						ratings.Add((name, b.Rating, string.IsNullOrWhiteSpace(b.Comment) ? null : b.Comment!.Trim()));
					}
					if (ratings.Select(r => r.Item).Distinct(StringComparer.OrdinalIgnoreCase).Count() != ratings.Count)
						return Fail(ResponseCode.BadRequest, "A behaviour item was sent twice");

					var remark = model.ClassTeacherRemark == null ? null : model.ClassTeacherRemark.Trim();
					if (remark != null && remark.Length > 1000)
						return Fail(ResponseCode.BadRequest, "The remark can be at most 1000 characters");

					using (var scope = _scopeFactory.Create("DbConnectionString"))
					{
						try
						{
							if (model.ClassTeacherRemark != null)
								await scope.Connection.ExecuteAsync(
									"UPDATE ReportCard SET ClassTeacherRemark=@Remark, ClassTeacherId=@UserId, UpdatedAt=GETUTCDATE() WHERE Id=@Id",
									new { Remark = remark, UserId = userId, Id = cardId }, scope.Transaction);

							foreach (var r in ratings)
							{
								var updated = await scope.Connection.ExecuteAsync(
									"UPDATE ReportCardBehaviour SET Rating=@Rating, Comment=@Comment WHERE CardId=@Id AND ItemName=@Item",
									new { r.Rating, r.Comment, Id = cardId, r.Item }, scope.Transaction);
								if (updated == 0)
									await scope.Connection.ExecuteAsync(
										"INSERT INTO ReportCardBehaviour (Id, CardId, ItemName, Rating, Comment) VALUES (NEWID(), @Id, @Item, @Rating, @Comment)",
										new { Id = cardId, r.Item, r.Rating, r.Comment }, scope.Transaction);
							}
							if (ratings.Count > 0)
								await scope.Connection.ExecuteAsync("UPDATE ReportCard SET UpdatedAt=GETUTCDATE() WHERE Id=@Id", new { Id = cardId }, scope.Transaction);

							await scope.CommitAsync();
						}
						catch
						{
							try { await scope.RollbackAsync(); } catch { }
							throw;
						}
					}

					_logger.Information("ReportCard: card {CardId} updated by {UserId} ({Ratings} rating(s))", cardId, userId, ratings.Count);
					return await GetCardAsync(cardId, claims);
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: error saving a card");
					return ErrorFail(ex, "An error occurred while saving the report card");
				}
			}
		}

		public async Task<BaseResponse> SetShowPositionAsync(Guid classroomId, Guid termId, bool show, AuthenticatedUserClaims claims)
		{
			using (LogContext.PushProperty("RequestedBy", claims?.UserId))
			{
				try
				{
					var (fail, userId, _) = await GuardClassAsync(claims, classroomId);
					if (fail != null) return fail;

					int changed;
					using (var scope = _scopeFactory.Create("DbConnectionString"))
					{
						try
						{
							changed = await scope.Connection.ExecuteAsync(
								"UPDATE ReportCard SET ShowPosition=@Show, UpdatedAt=GETUTCDATE() WHERE ClassroomId=@C AND TermId=@T AND CardType='Term' AND Status NOT IN ('PendingApproval','Approved','Published')",
								new { Show = show, C = classroomId, T = termId }, scope.Transaction);
							await scope.CommitAsync();
						}
						catch
						{
							try { await scope.RollbackAsync(); } catch { }
							throw;
						}
					}

					_logger.Information("ReportCard: position {State} for class {ClassroomId}, term {TermId} by {UserId} ({Count} card(s))", show ? "shown" : "hidden", classroomId, termId, userId, changed);
					return Ok(show ? "Class position will be shown on the report cards" : "Class position is hidden on the report cards", new { classroomId, termId, showPosition = show, cardsUpdated = changed });
				}
				catch (Exception ex)
				{
					_logger.Error(ex, "ReportCard: error changing position display");
					return ErrorFail(ex, "An error occurred while changing the position setting");
				}
			}
		}

		/// <summary>Class-level access: head teacher and administrators, or the class teacher of this class. Subject teachers work through the subject endpoints.</summary>
		private async Task<(BaseResponse? Fail, Guid UserId, Guid SchoolId)> GuardClassAsync(AuthenticatedUserClaims? claims, Guid classroomId)
		{
			if (!TryCaller(claims, out var userId, out var schoolId, out var role))
				return (Fail(ResponseCode.Unauthorized, "Invalid user context"), Guid.Empty, Guid.Empty);
			if (classroomId == Guid.Empty)
				return (Fail(ResponseCode.BadRequest, "A class is required"), userId, schoolId);

			var found = (await _query.QueryAsync<int>(
				"SELECT COUNT(*) FROM Classroom WHERE Id=@C AND SchoolId=@S AND IsActive=1",
				new Dictionary<string, object> { { "C", classroomId }, { "S", schoolId } })).FirstOrDefault();
			if (found == 0) return (Fail(ResponseCode.NotFound, "Class not found"), userId, schoolId);

			if (role is "HeadTeacher" or "Administrator" or "SuperAdministrator")
				return (null, userId, schoolId);
			if (role == "ClassTeacher")
			{
				var mine = (await _query.QueryAsync<int>(
					"SELECT COUNT(*) FROM ClassroomTeacher WHERE TeacherId=@U AND ClassroomId=@C AND SchoolId=@S AND IsActive=1",
					new Dictionary<string, object> { { "U", userId }, { "C", classroomId }, { "S", schoolId } })).FirstOrDefault();
				if (mine > 0) return (null, userId, schoolId);
			}
			return (Fail(ResponseCode.Forbidden, "Only this class's teacher, the head teacher or an administrator can do this"), userId, schoolId);
		}

		#endregion
	}
}
