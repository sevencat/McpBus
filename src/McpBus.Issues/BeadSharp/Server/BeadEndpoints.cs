using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BeadSharp.Core;
using BeadSharp.Core.Auth;
using BeadSharp.Core.Json;
using BeadSharp.Core.Rpc;
using BeadSharp.Core.Storage;
using BeadSharp.Core.Storage.Sqlite;
using BeadSharp.Core.Support;

namespace BeadSharp.Server;

/// <summary>
/// 把原 bds-server 的既有端点（<c>/health</c>、<c>/v1/projects</c>、<c>/v1/rpc</c>、<c>/v1/context</c> 与
/// <c>/ui</c> Web 控制台）挂载到 McpBus.Server 宿主上。与原 <c>BeadSharp.Server.Program</c> 行为保持一致：
/// 同一套 <see cref="ProjectRegistry"/> / <see cref="ServerAuthorizer"/> / <see cref="UserStore"/> 认证语义。
/// 同时提供 <c>/beads</c> 前缀（设计 §8.4），兼容按前缀连接 bds-server 的既有客户端。
/// </summary>
public static class BeadEndpoints
{
    public static void MapBeadEndpoints(WebApplication app, ProjectRegistry registry, UserStore users,
        ServerAuthorizer authorizer, SessionTokens sessions)
    {
        int? Authorize(HttpContext context, out string user)
        {
            if (authorizer.TryAuthenticate(context, sessions, out user)) return null;
            context.Response.Headers.WWWAuthenticate = "Basic realm=\"bds-server\"";
            return 401;
        }

        string Unauthorized()
        {
            return JsonSerializer.Serialize(
                new RpcResponse { Ok = false, Error = "authentication required (username/password or api key)", Code = "unauthorized" },
                BeadJsonContext.Default.RpcResponse);
        }

        // X-Api-Key 服务账号拥有全部项目权限；Basic 账号按 users.json 的 projects 白名单限制。
        bool AllowsProject(string user, string project) =>
            !users.Any || string.Equals(user, ServerAuthorizer.ServiceUser, StringComparison.Ordinal) ||
            users.AllowsProject(user, project);

        IResult Health() => Results.Text("ok");

        IResult Projects(HttpContext context)
        {
            if (Authorize(context, out var user) is { } code) return Results.Text(Unauthorized(), "application/json", Encoding.UTF8, code);

            var visible = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var project in registry.Projects)
            {
                if (AllowsProject(user, project.Key)) visible[project.Key] = project.Value;
            }
            return Results.Text(
                JsonSerializer.Serialize(visible, BeadJsonContext.Default.DictionaryStringString), "application/json");
        }

        async Task<IResult> Rpc(HttpContext context)
        {
            if (Authorize(context, out var user) is { } code)
            {
                return Results.Text(Unauthorized(), "application/json", Encoding.UTF8, code);
            }

            RpcRequest? request;
            try
            {
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                request = JsonSerializer.Deserialize(body, BeadJsonContext.Default.RpcRequest);
            }
            catch (JsonException)
            {
                request = null;
            }

            if (request is null || string.IsNullOrWhiteSpace(request.Op))
            {
                return Results.Text(
                    JsonSerializer.Serialize(new RpcResponse { Ok = false, Error = "invalid request body", Code = "invalid" },
                        BeadJsonContext.Default.RpcResponse),
                    "application/json", Encoding.UTF8, 400);
            }

            var requestedProject = request.Project;
            if (context.Request.Headers.TryGetValue("X-BeadSharp-Project", out var headerProject) &&
                !string.IsNullOrWhiteSpace(headerProject.ToString()))
            {
                requestedProject = headerProject.ToString();
            }

            RpcResponse response;
            try
            {
                var projectName = BeadsIds.SanitizeProject(string.IsNullOrWhiteSpace(requestedProject) ? "default" : requestedProject);
                if (!AllowsProject(user, projectName))
                {
                    return Results.Text(
                        JsonSerializer.Serialize(new RpcResponse
                        {
                            Ok = false,
                            Error = $"user '{user}' may not access project '{projectName}'",
                            Code = "forbidden"
                        }, BeadJsonContext.Default.RpcResponse),
                        "application/json", Encoding.UTF8, 403);
                }

                var project = registry.ResolveProject(projectName);
                var store = registry.GetStore(project);
                var result = StoreRpc.Dispatch(store, request.Op, request.Args);
                response = new RpcResponse { Ok = true, Result = result };
            }
            catch (BeadException ex)
            {
                response = new RpcResponse { Ok = false, Error = ex.Message, Code = ex.Code };
            }
            catch (SqliteException ex)
            {
                response = new RpcResponse { Ok = false, Error = ex.Message, Code = "sqlite" };
            }
            catch (Exception ex)
            {
                response = new RpcResponse { Ok = false, Error = ex.Message, Code = "server" };
            }

            return Results.Text(JsonSerializer.Serialize(response, BeadJsonContext.Default.RpcResponse), "application/json");
        }

        IResult Context(HttpContext context)
        {
            if (Authorize(context, out var user) is { } code) return Results.Text(Unauthorized(), "application/json", Encoding.UTF8, code);

            var visible = registry.Projects.Keys
                .Where(p => AllowsProject(user, p))
                .ToList();

            var payload = new Dictionary<string, string>
            {
                ["server"] = "bds-server",
                ["version"] = BeadVersion.SemVer,
                ["root"] = registry.Root,
                ["user"] = user,
                ["auth"] = authorizer.IsOpen ? "open" : "basic",
                ["projects"] = string.Join(",", visible)
            };
            return Results.Text(JsonSerializer.Serialize(payload, BeadJsonContext.Default.DictionaryStringString), "application/json");
        }

        void MapCore(string prefix)
        {
            app.MapGet(prefix + "/health", Health);
            app.MapGet(prefix + "/v1/projects", Projects);
            app.MapPost(prefix + "/v1/rpc", (Delegate)Rpc);
            app.MapGet(prefix + "/v1/context", Context);
        }

        MapCore("");
        MapCore("/beads");
        app.MapGet("/beads/ui", () => Results.Redirect(WebUi.Route));

        WebUi.Map(app, registry, users, authorizer, sessions);
    }
}
