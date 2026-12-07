using System;

namespace TechHub.Core.Entities
{
	/// <summary>
	/// Marker entity for the ReportCard table (the generic Dapper repositories derive the table name from the type).
	/// The report card service reads and writes with explicit SQL, so only the key is mapped here.
	/// </summary>
	public class ReportCard
	{
		public Guid Id { get; set; }
	}
}
