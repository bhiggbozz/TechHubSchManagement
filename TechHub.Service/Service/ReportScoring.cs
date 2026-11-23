using System;
using System.Collections.Generic;
using System.Linq;

namespace TechHub.Service.Service
{
	/// <summary>
	/// The report card arithmetic, with no database in it: item weights, the "skip it / count as zero" rule for items a
	/// student missed, CA + exam marks and the grade. Kept pure so every rule can be checked on its own.
	/// </summary>
	public static class ReportScoring
	{
		public class Item
		{
			public Guid Id { get; set; }
			/// <summary>Fixed share of the CA in percent; null shares what is left equally. Ignored for the exam item.</summary>
			public decimal? FixedWeight { get; set; }
			public bool IsExam { get; set; }
		}

		public class Entry
		{
			public decimal? Score { get; set; }
			public bool Taken { get; set; }
			public bool Pending { get; set; }
		}

		public class Result
		{
			public decimal? CaPercent { get; set; }
			public decimal? ExamPercent { get; set; }
			public decimal? CaMarks { get; set; }
			public decimal? ExamMarks { get; set; }
			public decimal? Total { get; set; }
			public string? Grade { get; set; }
			public bool ExamMissed { get; set; }
			public bool HasPending { get; set; }
			public int MissedCount { get; set; }
		}

		public static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

		/// <summary>
		/// The weight (percent of the CA, adding up to 100) each CA item carries for one student.
		/// Zero mode: every item counts, a missed one scores 0. Skip mode: a missed item is dropped; fixed-weight items keep
		/// their weight and the rest share what is left; if no shared item is left the remaining fixed weights are rescaled to 100.
		/// </summary>
		public static Dictionary<Guid, decimal> Weights(IReadOnlyList<Item> caItems, Func<Item, bool> isTaken, bool zeroMode)
		{
			var weights = new Dictionary<Guid, decimal>();
			var active = zeroMode ? caItems.ToList() : caItems.Where(isTaken).ToList();
			if (active.Count == 0) return weights;

			var fixedItems = active.Where(i => i.FixedWeight.HasValue).ToList();
			var shared = active.Where(i => !i.FixedWeight.HasValue).ToList();
			var fixedSum = fixedItems.Sum(i => i.FixedWeight!.Value);

			if (shared.Count > 0)
			{
				var left = Math.Max(0m, 100m - fixedSum);
				foreach (var i in fixedItems) weights[i.Id] = i.FixedWeight!.Value;
				foreach (var i in shared) weights[i.Id] = left / shared.Count;
			}
			else if (fixedSum > 0)
			{
				foreach (var i in fixedItems) weights[i.Id] = i.FixedWeight!.Value * 100m / fixedSum;
			}
			return weights;
		}

		/// <summary>One student's CA, exam, marks and grade. <paramref name="bandsDesc"/> is (grade, lowest score), highest first.</summary>
		public static Result Compute(
			IReadOnlyList<Item> items,
			IReadOnlyDictionary<Guid, Entry> entries,
			bool zeroMode,
			int caMaxMarks,
			int examMaxMarks,
			IReadOnlyList<(string Grade, decimal Min)> bandsDesc)
		{
			Entry E(Item i) => entries.TryGetValue(i.Id, out var e) ? e : new Entry();

			var ca = items.Where(i => !i.IsExam).ToList();
			var exam = items.FirstOrDefault(i => i.IsExam);
			var r = new Result
			{
				MissedCount = items.Count(i => !E(i).Taken),
				HasPending = items.Any(i => E(i).Taken && E(i).Pending)
			};

			var weights = Weights(ca, i => E(i).Taken, zeroMode);
			if (weights.Count > 0)
				r.CaPercent = Round(ca.Where(i => weights.ContainsKey(i.Id))
					.Sum(i => (E(i).Taken ? E(i).Score ?? 0m : 0m) * weights[i.Id] / 100m));

			if (exam != null)
			{
				var ee = E(exam);
				if (ee.Taken) r.ExamPercent = Round(ee.Score ?? 0m);
				else
				{
					r.ExamMissed = true;
					if (zeroMode) r.ExamPercent = 0m;
				}
			}

			if (exam == null)
			{
				// No exam item: the CA is the whole mark.
				r.CaMarks = r.CaPercent;
				r.Total = r.CaPercent;
			}
			else if (r.CaPercent == null && r.ExamPercent == null)
			{
				// nothing to total
			}
			else if (r.CaPercent == null)
			{
				r.ExamMarks = Round(r.ExamPercent!.Value * examMaxMarks / 100m);
				r.Total = r.ExamPercent;
			}
			else if (r.ExamPercent == null)
			{
				// Exam skipped: the CA stands on its own, scaled to 100.
				r.CaMarks = Round(r.CaPercent.Value * caMaxMarks / 100m);
				r.Total = r.CaPercent;
			}
			else
			{
				r.CaMarks = Round(r.CaPercent.Value * caMaxMarks / 100m);
				r.ExamMarks = Round(r.ExamPercent.Value * examMaxMarks / 100m);
				r.Total = Round(r.CaMarks.Value + r.ExamMarks.Value);
			}

			r.Grade = GradeFor(r.Total, bandsDesc);
			return r;
		}

		public static string? GradeFor(decimal? total, IReadOnlyList<(string Grade, decimal Min)> bandsDesc)
		{
			if (total == null) return null;
			foreach (var b in bandsDesc)
				if (total.Value >= b.Min) return b.Grade;
			return bandsDesc.Count > 0 ? bandsDesc[^1].Grade : null;
		}

		/// <summary>Which attempt counts: First (the official/first), Highest, or Latest. Null when the student has no usable attempt.</summary>
		public static T? PickAttempt<T>(IReadOnlyList<T> attempts, string rule, Func<T, int> attemptNumber, Func<T, decimal?> score, Func<T, bool> isOfficial) where T : class
		{
			if (attempts.Count == 0) return null;
			switch ((rule ?? "First").Trim().ToLowerInvariant())
			{
				case "highest":
					return attempts.OrderByDescending(a => score(a) ?? -1m).ThenBy(attemptNumber).First();
				case "latest":
					return attempts.OrderByDescending(attemptNumber).First();
				default:
					return attempts.Where(isOfficial).OrderBy(attemptNumber).FirstOrDefault()
						?? attempts.OrderBy(attemptNumber).First();
			}
		}
	}
}
