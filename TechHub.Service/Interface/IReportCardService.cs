using System;
using System.Threading.Tasks;
using TechHub.Core;
using TechHub.Core.Model;
using TechHub.Core.ViewModel.ReportCardModels;

namespace TechHub.Service.Interface
{
	/// <summary>
	/// Term report cards. Phase one: school settings, per-subject score items, generate/preview, manual scores,
	/// queued class build (totals, average, position, attendance) and the class teacher's behaviour ratings and remark.
	/// Approval, AI drafts and the print-data endpoints come in later phases.
	/// </summary>
	public interface IReportCardService
	{
		Task<BaseResponse> GetSettingsAsync(AuthenticatedUserClaims claims);
		Task<BaseResponse> SaveSettingsAsync(SaveReportSettingsViewModel model, AuthenticatedUserClaims claims);

		Task<BaseResponse> GetCandidatesAsync(Guid classroomId, Guid subjectId, Guid termId, AuthenticatedUserClaims claims);
		Task<BaseResponse> GetItemsAsync(Guid classroomId, Guid subjectId, Guid termId, AuthenticatedUserClaims claims);
		Task<BaseResponse> SaveItemsAsync(SaveScoreItemsViewModel model, AuthenticatedUserClaims claims);
		Task<BaseResponse> PreviewAsync(Guid classroomId, Guid subjectId, Guid termId, AuthenticatedUserClaims claims);
		Task<BaseResponse> GenerateAsync(Guid classroomId, Guid subjectId, Guid termId, AuthenticatedUserClaims claims);
		Task<BaseResponse> GetSheetAsync(Guid classroomId, Guid subjectId, Guid termId, AuthenticatedUserClaims claims);
		Task<BaseResponse> SetManualScoreAsync(ManualScoreViewModel model, AuthenticatedUserClaims claims);

		Task<BaseResponse> StartBuildAsync(BuildCardsViewModel model, AuthenticatedUserClaims claims);
		Task<BaseResponse> GetJobAsync(Guid jobId, AuthenticatedUserClaims claims);

		/// <summary>Runs a queued class build. Called by the background job; throws on failure so the job retries.</summary>
		Task RunBuildJobAsync(Guid jobId);

		Task<BaseResponse> ListCardsAsync(Guid classroomId, Guid termId, string? cardType, AuthenticatedUserClaims claims);
		Task<BaseResponse> GetCardAsync(Guid cardId, AuthenticatedUserClaims claims);
		Task<BaseResponse> SaveCardAsync(Guid cardId, SaveCardViewModel model, AuthenticatedUserClaims claims);
		Task<BaseResponse> SetShowPositionAsync(Guid classroomId, Guid termId, bool show, AuthenticatedUserClaims claims);

		// Approval and publishing
		Task<BaseResponse> SubmitCardAsync(Guid cardId, AuthenticatedUserClaims claims);
		Task<BaseResponse> ApproveCardAsync(Guid cardId, ApproveCardViewModel model, AuthenticatedUserClaims claims);
		Task<BaseResponse> RejectCardAsync(Guid cardId, RejectCardViewModel model, AuthenticatedUserClaims claims);
		Task<BaseResponse> PublishClassAsync(Guid classroomId, Guid termId, string? cardType, AuthenticatedUserClaims claims);

		// Frozen card data (what the frontend prints), and the student/parent views
		Task<BaseResponse> GetFrozenCardAsync(Guid cardId, AuthenticatedUserClaims claims);
		Task<BaseResponse> ClassPrintAsync(Guid classroomId, Guid termId, string? cardType, int page, int pageSize, AuthenticatedUserClaims claims);
		Task<BaseResponse> MyCardsAsync(AuthenticatedUserClaims claims);
		Task<BaseResponse> ChildCardsAsync(Guid studentId, AuthenticatedUserClaims claims);

		/// <summary>Public, no auth: verifies a printed card's QR token. Never returns scores, grades or remarks.</summary>
		Task<BaseResponse> VerifyCardAsync(Guid cardId, string? token);

		/// <summary>The frontend reports a failed print/render so it is saved in the application log.</summary>
		Task<BaseResponse> ReportClientErrorAsync(ClientErrorViewModel model, AuthenticatedUserClaims claims);
	}
}
