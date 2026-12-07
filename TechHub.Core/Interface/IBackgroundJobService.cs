namespace TechHub.BackgroundJobs.Interfaces;

	/// <summary>
	/// Service for enqueuing background jobs
	/// Abstracts Hangfire implementation
	/// </summary>
	public interface IBackgroundJobService
	{
		/// <summary>
		/// Enqueue media upload job to background queue
		/// Returns immediately, processing happens asynchronously
		/// </summary>
		/// <param name="mediaId">Media record ID</param>
		/// <param name="mediaKey">Unique media key</param>
		/// <param name="fileContent">File bytes to upload</param>
		/// <param name="originalFileName">Original file name</param>
		/// <param name="originalFileSize">Original file size in bytes</param>
		/// <param name="schoolId">School ID</param>
		/// <param name="mediaType">Media type (Video, Image, Document, Audio)</param>
		/// <returns>Job ID for tracking</returns>
		string EnqueueMediaUpload(Guid mediaId,string mediaKey,byte[] fileContent,string originalFileName,long originalFileSize,Guid schoolId,int mediaType);

		/// <summary>
		/// Schedule recurring cleanup job for orphaned temp files
		/// Runs daily at 2 AM
		/// </summary>
		void ScheduleMediaCleanup();

	/// <summary>
	/// ✅ NEW: Enqueue thumbnail generation job
	/// Generates video thumbnail and preview clip
	/// 
	/// CALLED AFTER:
	/// - Direct-to-CDN upload confirmed
	/// - Server-side upload completed
	/// 
	/// GENERATES:
	/// - Thumbnail image (frame at 2 seconds)
	/// - Preview clip (first 30 seconds)
	/// </summary>
	string EnqueueThumbnailGeneration(
		Guid mediaId,
		string publicId,
		Guid schoolId);

	/// <summary>
	/// ✅ NEW: Enqueue AI content analysis job
	/// Analyzes video for inappropriate content, quality, topics
	/// 
	/// CALLED AFTER:
	/// - Direct-to-CDN upload confirmed
	/// - Server-side upload completed
	/// 
	/// ANALYZES:
	/// - Content flags (inappropriate, educational)
	/// - Quality metrics (resolution, video, audio)
	/// - Key moments (intro, main content, summary)
	/// - Detected topics (subject matter)
	/// </summary>
	string EnqueueAIContentAnalysis(Guid mediaId,string cdnUrl,decimal? duration);

	/// <summary>
	/// ✅ NEW: Enqueue auto image generation for an approved lesson.
	/// Generates a teaching image from the lesson's aim + objectives in the
	/// background and attaches it as LessonMedia — no teacher click required.
	/// </summary>
	string EnqueueLessonImageGeneration(Guid lessonId, Guid schoolId, Guid userId);

	/// <summary>
	/// Enqueue the build of one class's report cards for a term. The ReportJob row (already committed)
	/// tracks progress and errors.
	/// </summary>
	string EnqueueReportCardBuild(Guid reportJobId);

	/// <summary>
	/// ✅ NEW: Schedule the daily cleanup of the ApplicationLogs table
	/// (rows older than 90 days, batched deletes of 5,000).
	/// Job id: "cleanup-application-logs".
	/// </summary>
	void ScheduleApplicationLogsCleanup();

	/// <summary>
	/// Schedule the daily sweep that marks stale InProgress QuizAttempt/
	/// AssessmentAttempt rows (past their time limit + grace, per
	/// AttemptExpiryPolicy) as Abandoned. Job id: "stale-attempt-cleanup".
	/// </summary>
	void ScheduleStaleAttemptCleanup();
}

