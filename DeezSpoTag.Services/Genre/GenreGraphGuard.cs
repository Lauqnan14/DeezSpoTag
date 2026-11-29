namespace DeezSpoTag.Services.Genre;

/// <summary>
/// The single depth-first parent-cycle check used by the researched and effective genre catalogs.
/// Each catalog supplies its own roots, parent lookup, and diagnostic wording.
/// </summary>
public static class GenreGraphGuard
{
    public static void EnsureAcyclic(
        IEnumerable<string> roots,
        Func<string, IEnumerable<string>> parents,
        Func<IEnumerable<string>, string> cycleMessage)
    {
        var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var stack = new List<string>();
        foreach (var root in roots)
        {
            Visit(root);
        }

        void Visit(string id)
        {
            if (state.TryGetValue(id, out var mark))
            {
                if (mark == 1)
                {
                    var start = stack.FindIndex(item => string.Equals(item, id, StringComparison.OrdinalIgnoreCase));
                    var cycle = start < 0 ? stack.Append(id) : stack.Skip(start).Append(id);
                    throw new InvalidOperationException(cycleMessage(cycle));
                }
                return;
            }
            state[id] = 1;
            stack.Add(id);
            foreach (var parent in parents(id))
            {
                Visit(parent);
            }
            stack.RemoveAt(stack.Count - 1);
            state[id] = 2;
        }
    }
}
