using AnimeTracker.Abstractions.Interfaces.Business;
using AnimeTracker.Abstractions.Models.Base.Refresh;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace AnimeTracker.Abstractions.Models.Entities;

public class RefreshRunEntity : RefreshRunBase, IEntity
{
	[BsonId]
	[BsonRepresentation(BsonType.ObjectId)]
	public ObjectId Id { get; set; }

	/// <summary>
	///     The scheduler's id of the job doing the run, which says whether anything will ever finish it.
	///     Null until the job is queued, and on the runs stored before the field existed.
	/// </summary>
	public string? JobId { get; set; }
}
