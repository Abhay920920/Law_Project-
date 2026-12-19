using NapixEcourtsApi.Configuration;
using NapixEcourtsApi.Services;

var builder = WebApplication.CreateBuilder(args);

// --- Configuration ---
builder.Services.Configure<NapixOptions>(
    builder.Configuration.GetSection(NapixOptions.SectionName));

// --- Core services ---
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll", policy =>
    {
        policy.AllowAnyOrigin()
              .AllowAnyMethod()
              .AllowAnyHeader();
    });
});

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo
    {
        Title = "NYAYA PATHA — NAPIX eCourts Integration",
        Version = "v1",
        Description = "Wraps NAPIX/eCourts High Court & District Court Case Status APIs (CNR search, " +
                      "case details, hearings, orders, judgments, show-business) behind a clean API."
    });
});

// --- NAPIX pipeline ---
Func<HttpMessageHandler> createResilientHandler = () => new SocketsHttpHandler
{
    PooledConnectionLifetime = TimeSpan.FromMinutes(1),
    PooledConnectionIdleTimeout = TimeSpan.FromSeconds(15),
    EnableMultipleHttp2Connections = false,
    SslOptions = new System.Net.Security.SslClientAuthenticationOptions
    {
        EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13
    }
};

builder.Services.AddHttpClient(nameof(NapixAuthService))
    .ConfigurePrimaryHttpMessageHandler(createResilientHandler);

builder.Services.AddSingleton<INapixAuthService>(sp =>
{
    var factory = sp.GetRequiredService<IHttpClientFactory>();
    var options = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<NapixOptions>>();
    return new NapixAuthService(factory.CreateClient(nameof(NapixAuthService)), options);
});

builder.Services.AddScoped<INapixCryptoService, NapixCryptoService>();
builder.Services.AddHttpClient<INapixEcourtsClient, NapixEcourtsClient>()
    .ConfigurePrimaryHttpMessageHandler(createResilientHandler);

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseCors("AllowAll");

// Guard non-Swagger API routes: require matching X-Api-Key if configured, or fail closed for non-loopback production calls
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
    {
        var opts = context.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptions<NapixOptions>>().Value;
        bool hasConfiguredKey = !string.IsNullOrWhiteSpace(opts.ApiAccessKey);
        var remoteIp = context.Connection.RemoteIpAddress;
        bool isLoopback = remoteIp == null || System.Net.IPAddress.IsLoopback(remoteIp);

        if (hasConfiguredKey)
        {
            if (!context.Request.Headers.TryGetValue("X-Api-Key", out var provided) ||
                !string.Equals(provided.ToString(), opts.ApiAccessKey, StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new { error = "Valid X-Api-Key header is required." });
                return;
            }
        }
        else if (!app.Environment.IsDevelopment() && !isLoopback)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "Napix:ApiAccessKey must be configured for non-loopback requests." });
            return;
        }
    }
    await next();
});

app.UseAuthorization();
app.MapGet("/", () => app.Environment.IsDevelopment() ? Results.Redirect("/swagger") : Results.Ok(new { service = "NapixEcourtsApi", status = "ok" }));
app.MapControllers();

app.Run();
