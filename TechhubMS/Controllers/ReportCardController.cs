using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using TechHub.Core.Constant;
using TechHub.Core;
using TechHub.Core.Model;
using TechHub.Core.ViewModel.ReportCardModels;
using TechHub.Service.Extension;
using TechHub.Service.Interface;

namespace TechhubMS.Controllers
{
	/// <summary>
	/// Term report cards (phase one): school settings, per-subject score items, generate/preview, manual scores,
	/// the queued class build, and the class teacher's behaviour ratings and remark.
	/// </summary>
	[ApiController]
	[Route("api/report-card")]
	[Authorize]
	[ServiceFilter(typeof(ReportCardFeatureFilter))]
	public class ReportCardController : ControllerBase
	{
		private const string Staff = "HeadTeacher,ClassTeacher,Administrator,SuperAdministrator";
		private const string ClassLevel = "HeadTeacher,ClassTeacher,Administrator,SuperAdministrator";
		private const string Approvers = "HeadTeacher,Administrator,SuperAdministrator";
		// Subject scores are specialist knowledge: only a subject teacher knows which quiz/assessment
		// belongs in their own subject's CA, so they're let in here (scoped to subjects they teach via
		// GuardSubjectAsync) even though they're excluded from every class-level card endpoint above.
		private const string SubjectStaff = "HeadTeacher,ClassTeacher,SubjectTeacher,Administrator,SuperAdministrator";

		private readonly IReportCardService _service;

		public ReportCardController(IReportCardService service)
		{
			_service = service;
		}

		private IActionResult Map(BaseResponse response) => response?.ResponseCode switch
		{
			ResponseCode.successful => Ok(response),
			ResponseCode.BadRequest => BadRequest(response),
			ResponseCode.NotFound => NotFound(response),
			ResponseCode.Forbidden => StatusCode(StatusCodes.Status403Forbidden, response),
			ResponseCode.Unauthorized => Unauthorized(response),
			ResponseCode.Conflict => Conflict(response),
			_ => StatusCode(StatusCodes.Status500InternalServerError, response)
		};

		#region Settings

		/// <summary>CA/exam split, grade bands (with defaults until the school saves its own), behaviour items and template choice.</summary>
		[HttpGet("settings")]
		[Authorize(Roles = Staff)]
		public async Task<IActionResult> GetSettings()
			=> Map(await _service.GetSettingsAsync(User.GetAuthenticatedUserClaims()));

		/// <summary>SuperAdministrator, or an Administrator with the ManageReportCards permission (512).</summary>
		[HttpPut("settings")]
		[Authorize(Roles = "Administrator,SuperAdministrator")]
		public async Task<IActionResult> SaveSettings([FromBody] SaveReportSettingsViewModel model)
			=> Map(await _service.SaveSettingsAsync(model, User.GetAuthenticatedUserClaims()));

		#endregion

		#region Subject scores

		/// <summary>The quizzes and assessments a teacher can pick for this class and subject (those in the term come first).</summary>
		[HttpGet("subjects/candidates")]
		[Authorize(Roles = SubjectStaff)]
		public async Task<IActionResult> Candidates([FromQuery] Guid classroomId, [FromQuery] Guid subjectId, [FromQuery] Guid termId)
			=> Map(await _service.GetCandidatesAsync(classroomId, subjectId, termId, User.GetAuthenticatedUserClaims()));

		/// <summary>The saved score items of a subject, with the missed-item rule and each item's effective weight.</summary>
		[HttpGet("subjects/items")]
		[Authorize(Roles = SubjectStaff)]
		public async Task<IActionResult> GetItems([FromQuery] Guid classroomId, [FromQuery] Guid subjectId, [FromQuery] Guid termId)
			=> Map(await _service.GetItemsAsync(classroomId, subjectId, termId, User.GetAuthenticatedUserClaims()));

		/// <summary>Replaces the subject's score items (weights, attempt rule, exam item) and its missed-item rule (Skip default, or Zero).</summary>
		[HttpPut("subjects/items")]
		[Authorize(Roles = SubjectStaff)]
		public async Task<IActionResult> SaveItems([FromBody] SaveScoreItemsViewModel model)
			=> Map(await _service.SaveItemsAsync(model, User.GetAuthenticatedUserClaims()));

		/// <summary>Works the scores out from the current attempts without saving anything.</summary>
		[HttpGet("subjects/preview")]
		[Authorize(Roles = SubjectStaff)]
		public async Task<IActionResult> Preview([FromQuery] Guid classroomId, [FromQuery] Guid subjectId, [FromQuery] Guid termId)
			=> Map(await _service.PreviewAsync(classroomId, subjectId, termId, User.GetAuthenticatedUserClaims()));

		/// <summary>Works the scores out and saves them. Manual scores and hand overrides are kept.</summary>
		[HttpPost("subjects/generate")]
		[Authorize(Roles = SubjectStaff)]
		public async Task<IActionResult> Generate([FromQuery] Guid classroomId, [FromQuery] Guid subjectId, [FromQuery] Guid termId)
			=> Map(await _service.GenerateAsync(classroomId, subjectId, termId, User.GetAuthenticatedUserClaims()));

		/// <summary>The last generated results with the saved entries (use after a manual score to see what is stored).</summary>
		[HttpGet("subjects/sheet")]
		[Authorize(Roles = SubjectStaff)]
		public async Task<IActionResult> Sheet([FromQuery] Guid classroomId, [FromQuery] Guid subjectId, [FromQuery] Guid termId)
			=> Map(await _service.GetSheetAsync(classroomId, subjectId, termId, User.GetAuthenticatedUserClaims()));

		/// <summary>Types a student's score for a manual item (or overrides an automatic one). A null score clears it. Generate afterwards to refresh totals.</summary>
		[HttpPut("subjects/score")]
		[Authorize(Roles = SubjectStaff)]
		public async Task<IActionResult> SetScore([FromBody] ManualScoreViewModel model)
			=> Map(await _service.SetManualScoreAsync(model, User.GetAuthenticatedUserClaims()));

		#endregion

		#region Class cards

		/// <summary>Queues the build of every student's card for a class and term. Returns a job to poll.</summary>
		[HttpPost("build")]
		[Authorize(Roles = ClassLevel)]
		public async Task<IActionResult> Build([FromBody] BuildCardsViewModel model)
			=> Map(await _service.StartBuildAsync(model, User.GetAuthenticatedUserClaims()));

		[HttpGet("jobs/{jobId:guid}")]
		[Authorize(Roles = Staff)]
		public async Task<IActionResult> Job(Guid jobId)
			=> Map(await _service.GetJobAsync(jobId, User.GetAuthenticatedUserClaims()));

		/// <summary>Every student of the class with their card status, average and position. cardType: Term (default) | CA.</summary>
		[HttpGet("cards")]
		[Authorize(Roles = ClassLevel)]
		public async Task<IActionResult> Cards([FromQuery] Guid classroomId, [FromQuery] Guid termId, [FromQuery] string? cardType)
			=> Map(await _service.ListCardsAsync(classroomId, termId, cardType, User.GetAuthenticatedUserClaims()));

		[HttpGet("cards/{cardId:guid}")]
		[Authorize(Roles = ClassLevel)]
		public async Task<IActionResult> Card(Guid cardId)
			=> Map(await _service.GetCardAsync(cardId, User.GetAuthenticatedUserClaims()));

		/// <summary>Behaviour ratings (1..ratingMax with an optional comment) and the class teacher's remark. Only while the card is a draft.</summary>
		[HttpPut("cards/{cardId:guid}")]
		[Authorize(Roles = ClassLevel)]
		public async Task<IActionResult> SaveCard(Guid cardId, [FromBody] SaveCardViewModel model)
			=> Map(await _service.SaveCardAsync(cardId, model, User.GetAuthenticatedUserClaims()));

		/// <summary>Show or hide the class position on every unapproved card of the class for the term.</summary>
		[HttpPut("classes/{classroomId:guid}/terms/{termId:guid}/show-position")]
		[Authorize(Roles = ClassLevel)]
		public async Task<IActionResult> ShowPosition(Guid classroomId, Guid termId, [FromBody] ShowPositionViewModel model)
			=> Map(await _service.SetShowPositionAsync(classroomId, termId, model?.Show ?? false, User.GetAuthenticatedUserClaims()));

		#endregion

		#region Approval and publishing

		/// <summary>Class teacher sends a finished draft for approval. Needs the class teacher's remark and generated subject results; locks the scores.</summary>
		[HttpPost("cards/{cardId:guid}/submit")]
		[Authorize(Roles = ClassLevel)]
		public async Task<IActionResult> Submit(Guid cardId)
			=> Map(await _service.SubmitCardAsync(cardId, User.GetAuthenticatedUserClaims()));

		/// <summary>Head teacher, or an administrator with ManageReportCards (SuperAdministrator always). Adds an optional remark and freezes the card. Scores cannot be changed.</summary>
		[HttpPost("cards/{cardId:guid}/approve")]
		[Authorize(Roles = Approvers)]
		public async Task<IActionResult> Approve(Guid cardId, [FromBody] ApproveCardViewModel? model)
			=> Map(await _service.ApproveCardAsync(cardId, model ?? new ApproveCardViewModel(), User.GetAuthenticatedUserClaims()));

		/// <summary>Sends a card back to the class teacher as a draft, with a note saying what to fix.</summary>
		[HttpPost("cards/{cardId:guid}/reject")]
		[Authorize(Roles = Approvers)]
		public async Task<IActionResult> Reject(Guid cardId, [FromBody] RejectCardViewModel model)
			=> Map(await _service.RejectCardAsync(cardId, model, User.GetAuthenticatedUserClaims()));

		/// <summary>Makes every approved card of the class and term visible to the student and their parents. Body cardType: Term (default) | CA.</summary>
		[HttpPost("classes/{classroomId:guid}/terms/{termId:guid}/publish")]
		[Authorize(Roles = Approvers)]
		public async Task<IActionResult> Publish(Guid classroomId, Guid termId, [FromBody] PublishClassViewModel? model)
			=> Map(await _service.PublishClassAsync(classroomId, termId, model?.CardType, User.GetAuthenticatedUserClaims()));

		#endregion

		#region Frozen card data, student and parent views

		/// <summary>The approved card exactly as it was frozen (the data the frontend prints from). Students and parents see only published cards of their own; position is removed unless the class teacher chose to show it.</summary>
		[HttpGet("cards/{cardId:guid}/print")]
		[Authorize(Roles = "Student,Parent," + ClassLevel)]
		public async Task<IActionResult> Print(Guid cardId)
			=> Map(await _service.GetFrozenCardAsync(cardId, User.GetAuthenticatedUserClaims()));

		/// <summary>Approved and published cards of a class for bulk printing, 10 per page by default (max 20). cardType: Term (default) | CA.</summary>
		[HttpGet("class-print")]
		[Authorize(Roles = ClassLevel)]
		public async Task<IActionResult> ClassPrint([FromQuery] Guid classroomId, [FromQuery] Guid termId, [FromQuery] string? cardType, [FromQuery] int page = 1, [FromQuery] int pageSize = 10)
			=> Map(await _service.ClassPrintAsync(classroomId, termId, cardType, page, pageSize, User.GetAuthenticatedUserClaims()));

		/// <summary>The signed-in student's published report cards, newest term first.</summary>
		[HttpGet("mine")]
		[Authorize(Roles = "Student")]
		public async Task<IActionResult> Mine()
			=> Map(await _service.MyCardsAsync(User.GetAuthenticatedUserClaims()));

		/// <summary>A parent's view of one of their own children's published report cards.</summary>
		[HttpGet("children/{studentId:guid}/cards")]
		[Authorize(Roles = "Parent")]
		public async Task<IActionResult> ChildCards(Guid studentId)
			=> Map(await _service.ChildCardsAsync(studentId, User.GetAuthenticatedUserClaims()));

		/// <summary>Public QR-scan verification: no auth, no tenant header, no scores. Confirms a printed card is genuine or says it isn't, with the same generic message either way.</summary>
		[HttpGet("verify/{cardId:guid}")]
		[AllowAnonymous]
		[SkipReportCardFeatureCheck]
		public async Task<IActionResult> Verify(Guid cardId, [FromQuery] string? token)
			=> Map(await _service.VerifyCardAsync(cardId, token));

		/// <summary>The frontend reports a failed load/render/print here; it is saved to the application log. Capped at 20 per user per hour. Never send scores or names.</summary>
		[HttpPost("client-error")]
		[SkipReportCardFeatureCheck]
		[Authorize(Roles = "Student,Parent," + Staff)]
		public async Task<IActionResult> ClientError([FromBody] ClientErrorViewModel model)
			=> Map(await _service.ReportClientErrorAsync(model, User.GetAuthenticatedUserClaims()));

		#endregion
	}

	/// <summary>Leaves out the per-school switch (the frontend error log must work even when cards are off).</summary>
	[AttributeUsage(AttributeTargets.Method)]
	public sealed class SkipReportCardFeatureCheckAttribute : Attribute { }

	/// <summary>
	/// Report cards are a per-school feature: every endpoint answers 403 until the school has the <c>report_card</c>
	/// feature switched on (POST /api/school-features). Runs after authentication, so the school comes from the token.
	/// </summary>
	public sealed class ReportCardFeatureFilter : IAsyncActionFilter
	{
		private readonly ISchoolFeatureService _features;

		public ReportCardFeatureFilter(ISchoolFeatureService features) => _features = features;

		public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			var skip = context.ActionDescriptor.EndpointMetadata.OfType<SkipReportCardFeatureCheckAttribute>().Any();
			if (!skip)
			{
				var claims = context.HttpContext.User.GetAuthenticatedUserClaims();
				if (!Guid.TryParse(claims?.SchoolId, out var schoolId) || !await _features.IsFeatureEnabledAsync(schoolId, FeatureKeys.ReportCard))
				{
					context.Result = new ObjectResult(new BaseResponse
					{
						ResponseCode = ResponseCode.Forbidden,
						ResponseMessage = "Report cards are not switched on for your school yet",
						Status = "failed"
					}) { StatusCode = StatusCodes.Status403Forbidden };
					return;
				}
			}
			await next();
		}
	}
}
