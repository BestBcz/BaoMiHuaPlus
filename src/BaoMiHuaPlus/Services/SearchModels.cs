namespace BaoMiHuaPlus.Services;

[Flags]
internal enum SearchSource { Library = 1, Drive = 2, Online = 4, All = Library | Drive | Online }
internal enum SearchField { All, Title, Director, Actor }
internal enum SearchSort { Default, Newest, Oldest, Title, Rating, FavoriteFirst }

internal sealed record SearchQuery(string Text, SearchField Field = SearchField.All, int Type = 0, string Year = "",
    string Director = "", string Actor = "", bool? Favorite = null, string Quality = "",
    bool IncludeLinkedFiles = false)
{
    internal bool LocalOnly => Director.Length > 0 || Actor.Length > 0 || Favorite.HasValue || Quality.Length > 0;
}
// Type 0 = unrestricted query, 1 = file, 2 = movie, 3 = series.
// Only Library records may be used to navigate to an indexed item.
// Online-only results always open a metadata view. File paths stay in memory.
internal sealed record SearchHit(SearchSource Source, int Type, string Title,
    string Id = "", string Year = "", string Poster = "", string Vote = "",
    string Original = "", string Overview = "", string[]? Directors = null, string[]? Actors = null,
    string FilePath = "", long? Bytes = null, LibraryEntry? Entry = null,
    LibraryFavorite? Favorite = null, string Match = "", string LinkedTitle = "");

internal sealed record SearchBatch(SearchHit[] Items, string Status = "", bool Partial = false, int NextPage = 0);

internal sealed record SearchPreferences(bool Posters = false, string DriveRoot = "",
    bool Remember = false, string[]? Recent = null)
{
    internal const int QueryLimit = 120;
    internal SearchPreferences Normalize()
    {
        var history = Remember ? (Recent ?? []).Where(s => !string.IsNullOrWhiteSpace(s) &&
            s.Length <= QueryLimit && !s.Any(char.IsControl)).Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray() : [];
        return this with { DriveRoot = DriveRoot ?? "", Recent = history };
    }

    internal SearchPreferences Record(string text) =>
        Remember ? (this with { Recent = [text, .. Recent ?? []] }).Normalize() : this;
}
