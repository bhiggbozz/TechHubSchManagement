using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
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
	public class ReportCardController : ControllerBase
	{
		private const string Staff = "SubjectTeacher,HeadTeacher,ClassTeacher,Administrator,SuperAdministrator";
		private const string ClassLevel = "HeadTeacher,ClassTeacher,Administrator,SuperAdministrator";
		private const string Approvers = "HeadTeacher,Administrator,SuperAdministrator";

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
		[Authorize(Roles = Staff)]
		public async Task<IActionResult> Candidates([FromQuery] Guid classroomId, [FromQuery] Guid subjectId, [FromQuery] Guid termId)
			=> Map(await _service.GetCandidatesAsync(classroomId, subjectId, termId, User.GetAuthenticatedUserClaims()));

		/// <summary>The saved score items of a subject, with the missed-item rule and each item's effective weight.</summary>
		[HttpGet("subjects/items")]
		[Authorize(Roles = Staff)]
		public async Task<IActionResult> GetItems([FromQuery] Guid classroomId, [FromQuery] Guid subjectId, [FromQuery] Guid termId)
			=> Map(await _service.GetItemsAsync(classroomId, subjectId, termId, User.GetAuthenticatedUserClaims()));

		/// <summary>Replaces the subject's score items (weights, attempt rule, exam item) and its missed-item rule (Skip default, or Zero).</summary>
		[HttpPut("subjects/items")]
		[Authorize(Roles = Staff)]
		public async Task<IActionResult> SaveItems([FromBody] SaveScoreItemsViewModel model)
			=> Map(await _service.SaveItemsAsync(model, User.GetAuthenticatedUserClaims()));

		/// <summary>Works the scores out from the current attempts without saving anything.</summary>
		[HttpGet("subjects/preview")]
		[Authorize(Roles = Staff)]
		public async Task<IActionResult> Preview([FromQuery] Guid classroomId, [FromQuery] Guid subjectId, [FromQuery] Guid termId)
			=> Map(await _service.PreviewAsync(classroomId, subjectId, termId, User.GetAuthenticatedUserClaims()));

		/// <summary>Works the scores out and saves them. Manual scores and hand overrides are kept.</summary>
		[HttpPost("subjects/generate")]
		[Authorize(Roles = Staff)]
		public async Task<IActionResult> Generate([FromQuery] Guid classroomId, [FromQuery] Guid subjectId, [FromQuery] Guid termId)
			=> Map(await _service.GenerateAsync(classroomId, subjectId, termId, User.GetAuthenticatedUserClaims()));

		/// <summary>The last generated results with the saved entries (use after a manual score to see what is stored).</summary>
		[HttpGet("subjects/sheet")]
		[Authorize(Roles = Staff)]
		public async Task<IActionResult> Sheet([FromQuery] Guid classroomId, [FromQuery] Guid subjectId, [FromQuery] Guid termId)
			=> Map(await _service.GetSheetAsync(classroomId, subjectId, termId, User.GetAuthenticatedUserClaims()));

		/// <summary>Types a student's score for a manual item (or overrides an automatic one). A null score clears it. Generate afterwards to refresh totals.</summary>
		[HttpPut("subjects/score")]
		[Authorize(Roles = Staff)]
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

		/// <summary>Every student of the class with their card status, average and position.</summary>
		[HttpGet("cards")]
		[Authorize(Roles = ClassLevel)]
		public async Task<IActionResult> Cards([FromQuery] Guid classroomId, [FromQuery] Guid termId)
			=> Map(await _service.ListCardsAsync(classroomId, termId, User.GetAuthenticatedUserClaims()));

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

		/// <summary>Makes every approved card of the class and term visible to the student and their parents.</summary>
		[HttpPost("classes/{classroomId:guid}/terms/{termId:guid}/publish")]
		[Authorize(Roles = Approvers)]
		public async Task<IActionResult> Publish(Guid classroomId, Guid termId)
			=> Map(await _service.PublishClassAsync(classroomId, termId, User.GetAuthenticatedUserClaims()));

		#endregion

		#region Frozen card data, student and parent views

		/// <summary>The approved card exactly as it was frozen (the data the frontend prints from). Students and parents see only published cards of their own; position is removed unless the class teacher chose to show it.</summary>
		[HttpGet("cards/{cardId:guid}/print")]
		[Authorize(Roles = "Student,Parent," + ClassLevel)]
		public async Task<IActionResult> Print(Guid cardId)
			=> Map(await _service.GetFrozenCardAsync(cardId, User.GetAuthenticatedUserClaims()));

		/// <summary>Approved and published cards of a class for bulk printing, 10 per page by default (max 20).</summary>
		[HttpGet("class-print")]
		[Authorize(Roles = ClassLevel)]
		public async Task<IActionResult> ClassPrint([FromQuery] Guid classroomId, [FromQuery] Guid termId, [FromQuery] int page = 1, [FromQuery] int pageSize = 10)
			=> Map(await _service.ClassPrintAsync(classroomId, termId, page, pageSize, User.GetAuthenticatedUserClaims()));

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

		/// <summary>The frontend reports a failed load/render/print here; it is saved to the application log. Capped at 20 per user per hour. Never send scores or names.</summary>
		[HttpPost("client-error")]
		[Authorize(Roles = "Student,Parent," + Staff)]
		public async Task<IActionResult> ClientError([FromBody] ClientErrorViewModel model)
			=> Map(await _service.ReportClientErrorAsync(model, User.GetAuthenticatedUserClaims()));

		#endregion
	}
}
