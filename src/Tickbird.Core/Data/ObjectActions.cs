namespace Tickbird.Core.Data;

/// <summary>How a tree action is confirmed before it runs.</summary>
public enum ObjectActionConfirm
{
    /// <summary>Runs at once (it changes nothing that matters: refresh, flush, clear a cache).</summary>
    None,
    /// <summary>Asks OK or Cancel.</summary>
    Confirm,
    /// <summary>The user types the name of the object first (it deletes data or makes it unavailable).</summary>
    TypeName
}

/// <summary>A value a tree action asks for before it runs (the name of a new index, an alias).</summary>
/// <param name="Name">The key the value is passed under.</param>
/// <param name="Label">The label of the box.</param>
/// <param name="Default">The text the box starts with.</param>
/// <param name="Required">True when the box may not be left empty.</param>
public sealed record ObjectActionInput(string Name, string Label, string? Default = null, bool Required = true)
{
    /// <summary>The values to choose from (a drop-down list instead of a text box); null for free text.</summary>
    public IReadOnlyList<string>? Choices { get; init; }

    /// <summary>True for a password: the box hides what is typed.</summary>
    public bool IsPassword { get; init; }
}

/// <summary>
/// A command a database offers on a node of the tree, beyond the shared ones (Elasticsearch: refresh, close or delete an
/// index). The node is the connection (database empty, see <see cref="ConnectionNode"/>), a group, or an object of a group. The client describes it and runs it (<see cref="DatabaseClient.RunObjectActionAsync"/>); the app shows it in the
/// node's menu, asks for its inputs and confirmation, and reloads the groups it changes.
/// </summary>
/// <param name="Id">What the client is asked to run.</param>
/// <param name="Title">The menu text (with "…" when it asks for something first).</param>
/// <param name="Icon">The menu icon (an icon name of the toolbar).</param>
public sealed record ObjectAction(string Id, string Title, string Icon)
{
    /// <summary>The database name that stands for the connection itself (its commands are cluster-wide).</summary>
    public const string ConnectionNode = "";

    public ObjectActionConfirm Confirm { get; init; }

    /// <summary>The question asked before the action runs. <c>{input}</c> is replaced by the value typed for that input.</summary>
    public string? ConfirmMessage { get; init; }

    /// <summary>
    /// For <see cref="ObjectActionConfirm.TypeName"/>: the input whose value must be typed again (the snapshot to delete),
    /// instead of the name of the node.
    /// </summary>
    public string? ConfirmNameInput { get; init; }

    /// <summary>The text of the button that runs the action in the confirmation.</summary>
    public string ConfirmButton { get; init; } = "OK";

    /// <summary>The values asked for first; empty when it asks for nothing.</summary>
    public IReadOnlyList<ObjectActionInput> Inputs { get; init; } = Array.Empty<ObjectActionInput>();

    /// <summary>The groups (databases) of the tree whose lists change, and are read again after the action.</summary>
    public IReadOnlyList<string> Reloads { get; init; } = Array.Empty<string>();

    /// <summary>When set, the action opens a query tab with this text and runs it, instead of being run by the client.</summary>
    public string? Query { get; init; }

    /// <summary>True to draw a line above the action in the menu (it starts a new kind of action).</summary>
    public bool StartsGroup { get; init; }

    /// <summary>True when the action removes the object itself, so its node is closed afterwards.</summary>
    public bool RemovesObject { get; init; }

    /// <summary>True for the action a double-click on the object runs (it has a <see cref="Query"/>), instead of the starter query.</summary>
    public bool OpensOnDoubleClick { get; init; }

    /// <summary>The confirmation question with the typed values put in place of <c>{input}</c>.</summary>
    public string? ConfirmText(IReadOnlyDictionary<string, string> input)
    {
        if (ConfirmMessage == null) return null;
        var text = ConfirmMessage;
        foreach (var (name, value) in input) text = text.Replace("{" + name + "}", value.Length == 0 ? "(none)" : value, StringComparison.Ordinal);
        return text;
    }
}
