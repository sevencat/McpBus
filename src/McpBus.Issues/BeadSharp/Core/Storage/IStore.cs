using BeadSharp.Core.Model;

namespace BeadSharp.Core.Storage;

/// <summary>
/// Storage contract shared by the embedded SQLite store and the remote (HTTP) store.
/// Every write is a single statement or an explicit transaction; the simplified
/// model assumes a single writer and no merge conflicts.
/// </summary>
public interface IStore : IDisposable
{
    string Backend { get; }

    string Location { get; }

    void EnsureSchema();

    string? GetMeta(string key);

    void SetMeta(string key, string value);

    string? GetConfig(string key);

    void SetConfig(string key, string value);

    void RemoveConfig(string key);

    Dictionary<string, string> AllConfig();

    Issue? GetIssue(string id);

    List<Issue> QueryIssues(IssueQuery query);

    int CountIssues(IssueQuery query);

    void InsertIssue(Issue issue);

    void UpdateIssue(Issue issue);

    void DeleteIssue(string id);

    bool IssueExists(string id);

    List<string> AllIssueIds();

    List<Dependency> QueryDependencies(string? issueId = null, string? dependsOnId = null, string? type = null);

    void InsertDependency(Dependency dependency);

    int RemoveDependency(string issueId, string dependsOnId, string? type);

    List<string> GetLabels(string issueId);

    void AddLabel(string issueId, string label);

    int RemoveLabel(string issueId, string label);

    void SetLabels(string issueId, List<string> labels);

    List<string> AllLabels();

    List<Comment> GetComments(string? issueId);

    void InsertComment(Comment comment);

    long AppendEvent(BeadEvent evt);

    List<BeadEvent> QueryEvents(long sinceSeq, int limit);

    long EventHead();

    void AppendRevision(string issueId, string actor, string snapshotJson, string createdAt);

    List<IssueRevision> QueryRevisions(string issueId, int limit);

    void BeginTransaction();

    void CommitTransaction();

    void RollbackTransaction();
}
