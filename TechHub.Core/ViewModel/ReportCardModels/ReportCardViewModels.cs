using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace TechHub.Core.ViewModel.ReportCardModels
{
	/// <summary>One grade band. The admin sets only the lowest score of each grade; the top of a band is derived from the next one up.</summary>
	public class GradeBandInput
	{
		[Required, StringLength(10, MinimumLength = 1)]
		public string Grade { get; set; } = string.Empty;

		[Range(0, 100)]
		public decimal MinScore { get; set; }

		[StringLength(100)]
		public string? Meaning { get; set; }
	}

	/// <summary>School-wide report card settings. Bands and behaviour items replace what the school had before.</summary>
	public class SaveReportSettingsViewModel
	{
		/// <summary>Marks the continuous assessment (CA) is worth. CaMaxMarks + ExamMaxMarks must be 100.</summary>
		[Range(0, 100)]
		public int CaMaxMarks { get; set; } = 40;

		[Range(0, 100)]
		public int ExamMaxMarks { get; set; } = 60;

		/// <summary>Highest behaviour rating (ratings run 1..RatingMax).</summary>
		[Range(3, 10)]
		public int RatingMax { get; set; } = 5;

		/// <summary>Third term also shows an annual summary.</summary>
		public bool AnnualSummary { get; set; }

		/// <summary>Frontend template key the admin picked; stored as given (max 50 characters).</summary>
		[StringLength(50)]
		public string? TemplateKey { get; set; }

		/// <summary>Frontend template options (colours, black-and-white, signature images...) as a JSON string.</summary>
		[StringLength(4000)]
		public string? TemplateOptions { get; set; }

		/// <summary>Boilerplate note shown on every card that term (e.g. resumption date, fees notice). Null/empty clears it.</summary>
		[StringLength(1000)]
		public string? DefaultAdditionalInfo { get; set; }

		/// <summary>Turns on the separate, scores-only Continuous Assessment report card for this school.</summary>
		public bool CaEnabled { get; set; }

		/// <summary>Frontend template key for the CA card. Independent of the term card's TemplateKey.</summary>
		[StringLength(50)]
		public string? CaTemplateKey { get; set; }

		/// <summary>Frontend template options for the CA card (colours, black-and-white...) as a JSON string.</summary>
		[StringLength(4000)]
		public string? CaTemplateOptions { get; set; }

		public List<GradeBandInput>? GradeBands { get; set; }

		/// <summary>The behaviour items shown on every card (max 30). Null keeps the current list.</summary>
		public List<string>? BehaviourItems { get; set; }
	}

	public class ScoreItemInput
	{
		/// <summary>Existing item id when editing; null for a new item.</summary>
		public Guid? Id { get; set; }

		/// <summary>Quiz | Assessment | Manual</summary>
		[Required]
		public string ItemType { get; set; } = string.Empty;

		/// <summary>Quiz code (Quiz) or assessment id (Assessment). Null for Manual.</summary>
		public string? SourceId { get; set; }

		[Required, StringLength(200, MinimumLength = 1)]
		public string Name { get; set; } = string.Empty;

		/// <summary>Fixed percentage of the CA this item is worth. Null = shares what is left equally. Ignored for the exam item.</summary>
		[Range(0.01, 100)]
		public decimal? FixedWeight { get; set; }

		/// <summary>The exam item. At most one per subject and term.</summary>
		public bool IsExam { get; set; }

		/// <summary>First | Highest | Latest (for Quiz/Assessment items).</summary>
		public string? AttemptRule { get; set; }
	}

	public class SaveScoreItemsViewModel
	{
		public Guid ClassroomId { get; set; }
		public Guid SubjectId { get; set; }
		public Guid TermId { get; set; }

		/// <summary>Skip (default) | Zero - what to do when a student missed an item. One rule for the whole subject.</summary>
		public string? MissedRule { get; set; }

		public List<ScoreItemInput> Items { get; set; } = new();
	}

	public class ManualScoreViewModel
	{
		public Guid ItemId { get; set; }
		public Guid StudentId { get; set; }

		/// <summary>0-100. Null clears the score (a manual item goes back to "not taken"; an overridden auto score returns to the system value on the next Generate).</summary>
		[Range(0, 100)]
		public decimal? ScorePercent { get; set; }
	}

	public class BuildCardsViewModel
	{
		public Guid ClassroomId { get; set; }
		public Guid TermId { get; set; }

		/// <summary>Term (default) | CA.</summary>
		public string? CardType { get; set; }
	}

	public class PublishClassViewModel
	{
		/// <summary>Term (default) | CA.</summary>
		public string? CardType { get; set; }
	}

	public class BehaviourRatingInput
	{
		[Required]
		public string ItemName { get; set; } = string.Empty;

		public int? Rating { get; set; }

		[StringLength(300)]
		public string? Comment { get; set; }
	}

	public class SaveCardViewModel
	{
		[StringLength(1000)]
		public string? ClassTeacherRemark { get; set; }

		/// <summary>Only the items sent are changed.</summary>
		public List<BehaviourRatingInput>? Behaviour { get; set; }
	}

	public class ShowPositionViewModel
	{
		public bool Show { get; set; }
	}

	public class ApproveCardViewModel
	{
		/// <summary>The head teacher's (or approver's) remark. Optional; scores cannot be changed here.</summary>
		[StringLength(1000)]
		public string? HeadTeacherRemark { get; set; }
	}

	public class RejectCardViewModel
	{
		/// <summary>What needs to change. Shown to the class teacher on the draft.</summary>
		[Required, StringLength(500)]
		public string Reason { get; set; } = string.Empty;
	}

	/// <summary>A failure on the frontend while loading, drawing or saving a report card, saved to the application log.</summary>
	public class ClientErrorViewModel
	{
		public Guid? CardId { get; set; }

		[StringLength(50)]
		public string? TemplateKey { get; set; }

		/// <summary>loading-data | drawing | saving-file | printing ...</summary>
		[StringLength(60)]
		public string? Step { get; set; }

		/// <summary>Same slot as Step under a different name (e.g. "card-print:load") — newer frontend call sites send this instead.</summary>
		[StringLength(60)]
		public string? Context { get; set; }

		[Required, StringLength(1000)]
		public string Message { get; set; } = string.Empty;

		/// <summary>Optional stack trace. Never send scores or student names.</summary>
		[StringLength(2000)]
		public string? Stack { get; set; }

		/// <summary>Browser and device details. Never send scores or student names.</summary>
		[StringLength(300)]
		public string? Device { get; set; }
	}
}
