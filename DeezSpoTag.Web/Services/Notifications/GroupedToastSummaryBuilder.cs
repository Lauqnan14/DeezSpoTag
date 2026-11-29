using System.Text.Json;

namespace DeezSpoTag.Web.Services.Notifications;

/// <summary>
/// Builds the on-screen summary payloads. Server state supplies the items; this type only
/// shapes them for the grouped toast renderer and never truncates the details list.
/// </summary>
public static class GroupedToastSummaryBuilder
{
    public sealed record Item(string Label, string Detail = "", string Link = "");

    public sealed record Summary(
        string Id,
        string Kind,
        string Message,
        string Type,
        IReadOnlyList<Item> Items);

    public static Summary Build(string id, string kind, string message, string type, IEnumerable<Item> items)
    {
        var materialized = items
            .Where(item => !string.IsNullOrWhiteSpace(item.Label))
            .Select(item => new Item(
                item.Label.Trim(),
                item.Detail?.Trim() ?? string.Empty,
                item.Link?.Trim() ?? string.Empty))
            .ToList();
        return new Summary(id.Trim(), kind.Trim(), message.Trim(), type.Trim(), materialized);
    }

    public static object ToSignalR(Summary summary)
        => new
        {
            message = summary.Message,
            type = summary.Type,
            summary = new
            {
                id = summary.Id,
                items = summary.Items.Select(item => new
                {
                    label = item.Label,
                    detail = item.Detail,
                    href = item.Link
                })
            }
        };

    public static string Serialize(Summary summary)
        => JsonSerializer.Serialize(ToSignalR(summary));
}
