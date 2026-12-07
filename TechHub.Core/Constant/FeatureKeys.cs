namespace TechHub.Core.Constant;

/// <summary>
/// Well-known feature keys stored in the SchoolFeature table.
/// A school must have the key present (IsEnabled = 1, IsActive = 1) before
/// the corresponding capability can be used.
/// </summary>
public static class FeatureKeys
{
	/// <summary>AI-generated teaching images attached to lessons.</summary>
	public const string ImageGeneration = "ai_image_generation";

	/// <summary>Live classes (teacher + up to 3 students, audio and board).</summary>
	public const string LiveClass = "live_class";

	/// <summary>Term report cards (scores, class build, approval, print data).</summary>
	public const string ReportCard = "report_card";
}
