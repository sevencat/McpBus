using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using BeadSharp.Core;
using BeadSharp.Core.Auth;
using BeadSharp.Core.Json;
using BeadSharp.Core.Model;
using BeadSharp.Core.Support;

namespace BeadSharp.Server;

/// <summary>
/// The built-in web console: a Quasar single-page app embedded as one gzip'd resource, plus the
/// small JSON API it talks to. Login uses the very same accounts as <c>bds</c> (HTTP Basic) — the
/// page posts them once to <c>/v1/session</c> and keeps an HMAC-signed cookie, so the SPA never
/// stores the password. Basic auth and <c>X-Api-Key</c> keep working for the CLI.
/// </summary>
internal static class WebUi
{
    public const string Route = "/ui";

    /// <summary>Embedded resource name; keep in sync with BeadSharp.Server.csproj.</summary>
    private const string PageResource = "BeadSharp.Server.WebUI.index.html.gz";

    private const string ContentType = "text/html; charset=utf-8";

    private static readonly Lazy<byte[]?> Page = new(ReadEmbedded, LazyThreadSafetyMode.ExecutionAndPublication);

    public static void Map(WebApplication app, ProjectRegistry registry, UserStore users,
        ServerAuthorizer authorizer, SessionTokens sessions)
    {
        app.MapGet("/", (HttpContext context) => Results.Redirect(Route));

        app.MapGet(Route, (HttpContext context) => ServePage(context));
        app.MapGet(Route + "/index.html", (HttpContext context) => ServePage(context));

        app.MapPost("/v1/session", async (HttpContext context) =>
        {
            WebSessionRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync(
                    context.Request.Body, BeadJsonContext.Default.WebSessionRequest, context.RequestAborted);
            }
            catch (JsonException)
            {
                request = null;
            }

            if (request is null || string.IsNullOrWhiteSpace(request.User))
            {
                return Json(new WebSessionDto { Ok = false, Error = "用户名和密码不能为空" }, 400);
            }

            if (users.Any && users.Verify(request.User, request.Password) != AuthOutcome.Ok)
            {
                // Same message for unknown user and wrong password: no account enumeration.
                return Json(new WebSessionDto { Ok = false, Error = "用户名或密码不正确" }, 401);
            }

            var name = users.Any ? request.User.Trim() : "anonymous";
            var token = sessions.Issue(name, DateTimeOffset.UtcNow);
            context.Response.Cookies.Append(SessionTokens.CookieName, token, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = context.Request.IsHttps,
                Path = "/",
                MaxAge = sessions.Lifetime
            });

            return Json(new WebSessionDto
            {
                Ok = true,
                User = name,
                Open = !users.Any,
                Projects = VisibleProjects(registry, users, name)
            });
        });

        app.MapGet("/v1/session", (HttpContext context) =>
        {
            if (authorizer.TryAuthenticate(context, sessions, out var user) is false)
            {
                return Json(new WebSessionDto { Ok = false, Error = "未登录或会话已过期" }, 401);
            }

            return Json(new WebSessionDto
            {
                Ok = true,
                User = user,
                Open = !users.Any,
                Projects = VisibleProjects(registry, users, user)
            });
        });

        app.MapDelete("/v1/session", (HttpContext context) =>
        {
            context.Response.Cookies.Delete(SessionTokens.CookieName, new CookieOptions { Path = "/" });
            return Json(new WebSessionDto { Ok = true });
        });

        app.MapGet("/v1/ui/projects", (HttpContext context) =>
        {
            if (authorizer.TryAuthenticate(context, sessions, out var user) is false) return UnauthorizedResult();

            var projects = new List<WebProjectDto>();
            foreach (var pair in registry.Projects)
            {
                if (users.Any && !users.AllowsProject(user, pair.Key)) continue;
                projects.Add(new WebProjectDto
                {
                    Name = pair.Key,
                    Database = pair.Value,
                    Issues = CountIssues(registry, pair.Key)
                });
            }

            projects.Sort(static (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            return Json(new WebProjectsDto { Projects = projects });
        });

        app.MapGet("/v1/ui/board", (HttpContext context) =>
        {
            if (authorizer.TryAuthenticate(context, sessions, out var user) is false) return UnauthorizedResult();
            if (ResolveProject(context, registry, users, user, out var project, out var denial) is false) return denial!;

            var includeClosed = IsTrue(context.Request.Query["include_closed"]);
            var service = Service(registry, project, user);
            var issues = service.List(new IssueQuery
            {
                All = true,
                IncludeClosed = true,
                IncludeTemplates = false,
                IncludeEphemeral = false,
                Limit = 0
            });

            // Archive = closed + `archived` label; keep it out either way.
            var visible = issues
                .Where(issue => !issue.Labels.Contains("archived", StringComparer.OrdinalIgnoreCase))
                .ToList();

            if (!includeClosed)
            {
                visible = HideClosed(visible);
            }

            return Json(new WebBoardDto
            {
                Issues = visible,
                Total = visible.Count,
                Version = BeadVersion.SemVer
            });
        });

        app.MapGet("/v1/ui/issue/{id}", (HttpContext context, string id) =>
        {
            if (authorizer.TryAuthenticate(context, sessions, out var user) is false) return UnauthorizedResult();
            if (ResolveProject(context, registry, users, user, out var project, out var denial) is false) return denial!;

            var service = Service(registry, project, user);
            var issue = service.RequireIssue(id);
            return Json(new WebIssueDetailDto
            {
                Issue = issue,
                Comments = service.Comments(id),
                History = service.History(id, 100),
                Children = service.Children(id)
            });
        });

        app.MapPost("/v1/ui/issues", async (HttpContext context) =>
        {
            if (authorizer.TryAuthenticate(context, sessions, out var user) is false) return UnauthorizedResult();
            if (ResolveProject(context, registry, users, user, out var project, out var denial) is false) return denial!;

            WebCreateRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync(
                    context.Request.Body, BeadJsonContext.Default.WebCreateRequest, context.RequestAborted);
            }
            catch (JsonException)
            {
                request = null;
            }

            if (request is null || string.IsNullOrWhiteSpace(request.Title))
            {
                return Json(new WebOkDto { Ok = false, Error = "标题不能为空" }, 400);
            }

            return Mutate(() =>
            {
                var issue = Service(registry, project, user).Create(request.ToCreateRequest());
                return Json(issue);
            });
        });

        app.MapPost("/v1/ui/issue/{id}/comment", async (HttpContext context, string id) =>
        {
            if (authorizer.TryAuthenticate(context, sessions, out var user) is false) return UnauthorizedResult();
            if (ResolveProject(context, registry, users, user, out var project, out var denial) is false) return denial!;

            WebCommentRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync(
                    context.Request.Body, BeadJsonContext.Default.WebCommentRequest, context.RequestAborted);
            }
            catch (JsonException)
            {
                request = null;
            }

            if (request is null || string.IsNullOrWhiteSpace(request.Text))
            {
                return Json(new WebOkDto { Ok = false, Error = "评论内容不能为空" }, 400);
            }

            return Mutate(() => Json(Service(registry, project, user).AddComment(id, request.Text)));
        });

        app.MapPost("/v1/ui/issue/{id}/close", async (HttpContext context, string id) =>
        {
            if (authorizer.TryAuthenticate(context, sessions, out var user) is false) return UnauthorizedResult();
            if (ResolveProject(context, registry, users, user, out var project, out var denial) is false) return denial!;

            var request = await ReadOptionalAsync<WebCloseRequest>(
                context, BeadJsonContext.Default.WebCloseRequest, context.RequestAborted);
            return Mutate(() => Json(Service(registry, project, user).Close([id], request?.Reason).FirstOrDefault()));
        });

        app.MapPost("/v1/ui/issue/{id}/reopen", (HttpContext context, string id) =>
        {
            if (authorizer.TryAuthenticate(context, sessions, out var user) is false) return UnauthorizedResult();
            if (ResolveProject(context, registry, users, user, out var project, out var denial) is false) return denial!;

            return Mutate(() => Json(Service(registry, project, user).Reopen([id], null).FirstOrDefault()));
        });

        app.MapPost("/v1/ui/issue/{id}/archive", (HttpContext context, string id) =>
        {
            if (authorizer.TryAuthenticate(context, sessions, out var user) is false) return UnauthorizedResult();
            if (ResolveProject(context, registry, users, user, out var project, out var denial) is false) return denial!;

            return Mutate(() =>
            {
                var service = Service(registry, project, user);
                var issue = service.RequireIssue(id);
                if (!Statuses.IsClosed(issue.Status)) service.Close([id], "archived");
                service.AddLabels([id], ["archived"]);
                return Json(new WebOkDto());
            });
        });

        app.MapDelete("/v1/ui/issue/{id}", (HttpContext context, string id) =>
        {
            if (authorizer.TryAuthenticate(context, sessions, out var user) is false) return UnauthorizedResult();
            if (ResolveProject(context, registry, users, user, out var project, out var denial) is false) return denial!;

            return Mutate(() =>
            {
                Service(registry, project, user).Delete([id]);
                return Json(new WebOkDto());
            });
        });
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// Hides closed issues unless an unfinished ancestor still needs them for its progress rollup —
    /// same rule the desktop client uses ("显示已关闭" only affects finished branches).
    /// </summary>
    private static List<Issue> HideClosed(List<Issue> issues)
    {
        var byId = issues.ToDictionary(issue => issue.Id, StringComparer.OrdinalIgnoreCase);
        var parentOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var issue in issues)
        {
            var edge = issue.Dependencies.FirstOrDefault(dep => dep.Type == DepTypes.ParentChild);
            if (edge is not null && !string.Equals(edge.DependsOnId, issue.Id, StringComparison.OrdinalIgnoreCase))
            {
                parentOf[issue.Id] = edge.DependsOnId;
            }
        }

        bool NeedsForRollup(Issue issue)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var current = issue;
            while (true)
            {
                if (!parentOf.TryGetValue(current.Id, out var parentId)) return false;
                if (!seen.Add(parentId)) return false;
                if (!byId.TryGetValue(parentId, out var parent)) return false;
                if (!Statuses.IsClosed(parent.Status)) return true;
                current = parent;
            }
        }

        var kept = new List<Issue>(issues.Count);
        foreach (var issue in issues)
        {
            if (!Statuses.IsClosed(issue.Status) || NeedsForRollup(issue)) kept.Add(issue);
        }
        return kept;
    }

    /// <summary>A service bound to one project and the logged-in actor; cheap enough per request.</summary>
    private static BeadService Service(ProjectRegistry registry, string project, string actor) =>
        new(registry.GetStore(project), registry.GetWorkspace(project), actor);

    private static List<string> VisibleProjects(ProjectRegistry registry, UserStore users, string user) =>
        registry.Projects.Keys
            .Where(project => !users.Any || users.AllowsProject(user, project))
            .OrderBy(project => project, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static int CountIssues(ProjectRegistry registry, string project)
    {
        try
        {
            return registry.GetStore(project).CountIssues(new IssueQuery { All = true, IncludeClosed = true, Limit = 0 });
        }
        catch (BeadException)
        {
            return 0;
        }
    }

    /// <summary>Resolves <c>?project=</c> (or the RPC header) and enforces the account's project list.</summary>
    private static bool ResolveProject(HttpContext context, ProjectRegistry registry, UserStore users,
        string user, out string project, out IResult? denial)
    {
        denial = null;
        var requested = context.Request.Query["project"].ToString();
        if (string.IsNullOrWhiteSpace(requested) &&
            context.Request.Headers.TryGetValue("X-BeadSharp-Project", out var header))
        {
            requested = header.ToString();
        }

        try
        {
            project = registry.ResolveProject(requested);
        }
        catch (BeadException ex)
        {
            project = "";
            denial = Json(new WebOkDto { Ok = false, Error = ex.Message }, 404);
            return false;
        }

        if (users.Any && !users.AllowsProject(user, project))
        {
            denial = Json(new WebOkDto { Ok = false, Error = $"user '{user}' may not access project '{project}'" }, 403);
            return false;
        }

        return true;
    }

    private static IResult Mutate(Func<IResult> action)
    {
        try
        {
            return action();
        }
        catch (BeadException ex)
        {
            return Json(new WebOkDto { Ok = false, Error = ex.Message }, 400);
        }
        catch (Exception ex)
        {
            return Json(new WebOkDto { Ok = false, Error = ex.Message }, 500);
        }
    }

    private static bool IsTrue(string? value) =>
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "1", StringComparison.Ordinal) ||
        string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase);

    private static IResult UnauthorizedResult() =>
        Json(new WebOkDto { Ok = false, Error = "未登录或会话已过期" }, 401);

    private static IResult Json<T>(T? value, int status = 200) where T : class =>
        Results.Text(JsonSerializer.Serialize(value, BeadJson.Info<T?>()), "application/json", Encoding.UTF8, status);

    private static async Task<T?> ReadOptionalAsync<T>(HttpContext context, JsonTypeInfo<T> info, CancellationToken cancellationToken)
        where T : class
    {
        if (context.Request.ContentLength is 0 or null) return null;
        try
        {
            return await JsonSerializer.DeserializeAsync(context.Request.Body, info, cancellationToken);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ page

    private static IResult ServePage(HttpContext context)
    {
        var page = Page.Value;
        if (page is null)
        {
            return Results.Text(
                "管理页面资源缺失：请在 src/BeadSharp.Server/ui 下执行 npm install && npm run build，"
                + "会把 WebUI/index.html.gz 写回并内嵌进程序集。",
                "text/plain", Encoding.UTF8, 404);
        }

        var etag = $"\"{page.Length:x}\"";
        context.Response.Headers.CacheControl = "no-cache";
        if (context.Request.Headers.IfNoneMatch.ToString().Contains(etag, StringComparison.Ordinal))
        {
            context.Response.StatusCode = StatusCodes.Status304NotModified;
            return Results.Empty;
        }

        context.Response.Headers.ETag = etag;
        return Results.Bytes(page, ContentType);
    }

    private static byte[]? ReadEmbedded()
    {
        using var stream = typeof(WebUi).Assembly.GetManifestResourceStream(PageResource);
        if (stream is null) return null;

        using var gunzip = new GZipStream(stream, CompressionMode.Decompress);
        using var buffer = new MemoryStream();
        gunzip.CopyTo(buffer);
        return buffer.ToArray();
    }
}
