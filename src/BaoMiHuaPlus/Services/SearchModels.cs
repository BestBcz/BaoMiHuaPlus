namespace BaoMiHuaPlus.Services;

internal enum SearchField { All, Title, Director, Actor }
internal enum SearchSort { Default, Newest, Oldest, Title, Rating, FavoriteFirst }

internal sealed record SearchQuery(string Text, SearchField Field = SearchField.All, int Type = 0, string Year = "",
    string Director = "", string Actor = "", bool? Favorite = null, string Quality = "")
{
    internal bool LocalOnly => Director.Length > 0 || Actor.Length > 0 || Favorite.HasValue || Quality.Length > 0;
}
// The client uses 2 for movies and 3 for series. Category 1 is requested only from the original Other tab.
internal sealed record SearchHit(int Type, string Title, string Id = "", string Year = "", string Poster = "",
    string Vote = "", string[]? Directors = null, string[]? Actors = null, LibraryEntry? Entry = null,
    LibraryFavorite? Favorite = null, string Match = "",
    Filmly.Helpers.NtHelperRecord.Search_Video_RES.SearchVideoInfo? Native = null)
{
    internal string Key => $"{Type}:{Id}";
    internal StorageKind Storage => (Entry?.Analysis?.Storage ?? StorageKind.Unknown) |
        LibrarySearch.StorageOf(Native?.file?.drive_path_info?.drive_type);
}

internal sealed record SearchBatch(SearchHit[] Items, string Status = "", bool Partial = false);

internal sealed record SearchPreferences(bool Remember = false, string[]? Recent = null)
{
    internal const int QueryLimit = 120;
    internal SearchPreferences Normalize()
    {
        var history = Remember ? (Recent ?? []).Where(s => !string.IsNullOrWhiteSpace(s) &&
            s.Length <= QueryLimit && !s.Any(char.IsControl)).Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray() : [];
        return this with { Recent = history };
    }

    internal SearchPreferences Record(string text) =>
        Remember ? (this with { Recent = [text, .. Recent ?? []] }).Normalize() : this;
}
