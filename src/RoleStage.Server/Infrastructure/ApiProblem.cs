using Microsoft.AspNetCore.Mvc;

namespace RoleStage.Server.Infrastructure;

/// <summary>API 錯誤：problem+json，帶機器可判斷的 code。</summary>
public static class ApiProblem
{
    public static ObjectResult Create(int status, string code, string title)
    {
        var p = new ProblemDetails { Status = status, Title = title };
        p.Extensions["code"] = code;
        return new ObjectResult(p) { StatusCode = status, ContentTypes = { "application/problem+json" } };
    }

    public static ObjectResult NotFound(string code, string title) => Create(404, code, title);
    public static ObjectResult BadRequest(string code, string title) => Create(400, code, title);
    public static ObjectResult Conflict(string code, string title) => Create(409, code, title);
    public static ObjectResult Forbidden(string code, string title) => Create(403, code, title);

    public static Task WriteAsync(HttpContext ctx, int status, string code, string title)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/problem+json";
        return ctx.Response.WriteAsJsonAsync(new { status, title, code }, options: null, contentType: "application/problem+json");
    }
}
