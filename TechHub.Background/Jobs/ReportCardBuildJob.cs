using Hangfire;
using Serilog.Context;
using TechHub.Service.Interface;

namespace TechHub.Background.Jobs;

/// <summary>
/// Builds every student's report card for one class and term (average, class position, attendance).
/// One job per class and term, queued when a teacher presses "build". The work, the progress row in
/// ReportJob and the error logging live in <see cref="IReportCardService.RunBuildJobAsync"/>.
/// Runs on the "default" queue: it is the one the Hangfire server listens to besides critical and low.
/// </summary>
public class ReportCardBuildJob
{
	private readonly IReportCardService _service;

	public ReportCardBuildJob(IReportCardService service)
	{
		_service = service;
	}

	[Queue("default")]
	[AutomaticRetry(Attempts = 2, DelaysInSeconds = new[] { 30, 120 })]
	public async Task ExecuteAsync(Guid jobId)
	{
		using (LogContext.PushProperty("JobType", "ReportCardBuild"))
		{
			await _service.RunBuildJobAsync(jobId);
		}
	}
}
