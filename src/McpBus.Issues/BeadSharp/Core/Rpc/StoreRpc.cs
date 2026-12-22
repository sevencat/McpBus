using System.Text.Json;
using BeadSharp.Core.Json;
using BeadSharp.Core.Model;
using BeadSharp.Core.Storage;
using BeadSharp.Core.Support;

namespace BeadSharp.Core.Rpc;

/// <summary>
/// Translates one RPC operation into <see cref="IStore"/> calls. Kept in Core so the
/// client (<see cref="Storage.Remote.RemoteStore"/>) and the server share one contract.
/// </summary>
public static class StoreRpc
{
    public static readonly string[] Operations =
    [
        "store.ensure",
        "meta.get", "meta.set",
        "config.get", "config.set", "config.remove", "config.all",
        "issue.get", "issue.query", "issue.count", "issue.insert", "issue.update", "issue.delete",
        "issue.exists", "issue.ids",
        "dep.query", "dep.insert", "dep.remove",
        "label.get", "label.add", "label.remove", "label.set", "label.all",
        "comment.get", "comment.add",
        "event.append", "event.query", "event.head",
        "history.append", "history.query"
    ];

    public static JsonElement? Dispatch(IStore store, string op, JsonElement args)
    {
        switch (op)
        {
            case "store.ensure":
                store.EnsureSchema();
                return null;

            case "meta.get":
                return Text(store.GetMeta(Arg<IdArg>(args).Id));
            case "meta.set":
            {
                var arg = Arg<KeyValueArg>(args);
                store.SetMeta(arg.Key, arg.Value);
                return null;
            }

            case "config.get":
                return Text(store.GetConfig(Arg<IdArg>(args).Id));
            case "config.set":
            {
                var arg = Arg<KeyValueArg>(args);
                store.SetConfig(arg.Key, arg.Value);
                return null;
            }
            case "config.remove":
                store.RemoveConfig(Arg<IdArg>(args).Id);
                return null;
            case "config.all":
                return BeadJson.ToElement(store.AllConfig());

            case "issue.get":
            {
                var issue = store.GetIssue(Arg<IdArg>(args).Id);
                return issue is null ? null : BeadJson.ToElement(issue);
            }
            case "issue.query":
                return BeadJson.ToElement(store.QueryIssues(Arg<IssueQuery>(args)));
            case "issue.count":
                return Number(store.CountIssues(Arg<IssueQuery>(args)));
            case "issue.insert":
                store.InsertIssue(Arg<Issue>(args));
                return null;
            case "issue.update":
                store.UpdateIssue(Arg<Issue>(args));
                return null;
            case "issue.delete":
                store.DeleteIssue(Arg<IdArg>(args).Id);
                return null;
            case "issue.exists":
                return BeadJson.ToElement(store.IssueExists(Arg<IdArg>(args).Id));
            case "issue.ids":
                return BeadJson.ToElement(store.AllIssueIds());

            case "dep.query":
            {
                var arg = Arg<DependencyQueryArg>(args);
                return BeadJson.ToElement(store.QueryDependencies(arg.IssueId, arg.DependsOnId, arg.Type));
            }
            case "dep.insert":
                store.InsertDependency(Arg<Dependency>(args));
                return null;
            case "dep.remove":
            {
                var arg = Arg<DependencyRemoveArg>(args);
                return Number(store.RemoveDependency(arg.IssueId, arg.DependsOnId, arg.Type));
            }

            case "label.get":
                return BeadJson.ToElement(store.GetLabels(Arg<IdArg>(args).Id));
            case "label.add":
            {
                var arg = Arg<LabelArg>(args);
                store.AddLabel(arg.IssueId, arg.Label);
                return null;
            }
            case "label.remove":
            {
                var arg = Arg<LabelArg>(args);
                return Number(store.RemoveLabel(arg.IssueId, arg.Label));
            }
            case "label.set":
            {
                var arg = Arg<LabelListArg>(args);
                store.SetLabels(arg.IssueId, arg.Labels);
                return null;
            }
            case "label.all":
                return BeadJson.ToElement(store.AllLabels());

            case "comment.get":
                return BeadJson.ToElement(store.GetComments(Arg<IssueIdArg>(args).IssueId));
            case "comment.add":
                store.InsertComment(Arg<Comment>(args));
                return null;

            case "event.append":
                return Number(store.AppendEvent(Arg<BeadEvent>(args)));
            case "event.query":
            {
                var arg = Arg<EventsQueryArg>(args);
                return BeadJson.ToElement(store.QueryEvents(arg.Since, arg.Limit));
            }
            case "event.head":
                return Number(store.EventHead());

            case "history.append":
            {
                var arg = Arg<RevisionAppendArg>(args);
                store.AppendRevision(arg.IssueId, arg.Actor, arg.Snapshot, arg.CreatedAt);
                return null;
            }
            case "history.query":
            {
                var arg = Arg<RevisionQueryArg>(args);
                return BeadJson.ToElement(store.QueryRevisions(arg.IssueId, arg.Limit));
            }

            default:
                throw new BeadException($"unknown operation: {op}", 2, "unknown_op");
        }
    }

    private static T Arg<T>(JsonElement args) where T : new() =>
        args.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? new T()
            : BeadJson.FromElement<T>(args) ?? new T();

    private static JsonElement? Text(string? value) =>
        value is null ? null : BeadJson.ToElement(value);

    private static JsonElement Number(long value) =>
        JsonSerializer.SerializeToElement(value, BeadJsonContext.Default.Int64);
}
