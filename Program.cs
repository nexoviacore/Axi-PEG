using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Serilog;
using AxExtend;
using AxExtend.Interface;
using AxPeg.Exceptions;
using AxPeg.Lib;
using AxPeg.Lib.Interfaces;

var builder = WebApplication.CreateBuilder(args);

// Configure Serilog
Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration)
    .CreateLogger();

builder.Host.UseSerilog();

// Add services to the container.
builder.Services.AddSingleton<IConfiguration>(builder.Configuration);
builder.Services.AddScoped<IAxExtend, AxExtend.AxExtend>();
// One ARM trace log per request (ARM's ARMLogTraceService): the routes enable it when the request sends Trace.
builder.Services.AddScoped<ARMCommon.Interface.IARMLogTraceService, ARMCommon.Helpers.ARMLogTraceService>();
builder.Services.AddScoped<IRedisCacheService, RedisCacheService>();
builder.Services.AddScoped<AxPeg.Repositories.Interfaces.IAxPegRepository, AxPeg.Repositories.AxPegRepository>();
builder.Services.AddScoped<AxPeg.Lib.Interfaces.IAxRuntime, AxPeg.Lib.AxRuntime>();
// Form runtime on the ARM microservice libraries (AxStructDef, AxParser, AxValidate) + the ported FormDataStore.
builder.Services.AddScoped<AxPeg.Services.FormRuntime.ArmAxpertRuntime>();
builder.Services.AddScoped<AxPeg.Services.Peg.Actions.IPegFormRuntime, AxPeg.Services.FormRuntime.ArmFormRuntime>();
// RabbitMQ (uPublishToRMQ: TPublishToRMQ) through ARM's ARMPushToQueue; mail (uXSMTP) through its own queue, whose consumer calls AxMessageHub.
builder.Services.AddScoped<AxPeg.Services.Peg.Actions.ArmQueueClient>();
builder.Services.AddScoped<AxPeg.Services.Peg.Actions.PegMailQueue>();
builder.Services.AddScoped<AxPeg.Services.Peg.Actions.PublishToRMQ>();
builder.Services.AddScoped<AxPeg.Services.Peg.Actions.IPegActionsMessaging>(sp => sp.GetRequiredService<AxPeg.Services.Peg.Actions.PublishToRMQ>());
// Amendments (uAxAmend: TAxAmend): one object serves SaveAmend (TAxPEG) and AcceptAmend / DiscardAmend (the actions).
builder.Services.AddScoped<AxPeg.Services.Peg.AxAmend>();
builder.Services.AddScoped<AxPeg.Services.Peg.Actions.IPegAmendRuntime>(sp => sp.GetRequiredService<AxPeg.Services.Peg.AxAmend>());
builder.Services.AddScoped<AxPeg.Services.Peg.Actions.AxPegActionsEngine>();
builder.Services.AddScoped<AxPeg.Services.Peg.IPegTaskActions, AxPeg.Services.Peg.Actions.PegTaskActions>();
builder.Services.AddScoped<AxPeg.Services.Peg.IPegNotificationPublisher>(sp => sp.GetRequiredService<AxPeg.Services.Peg.Actions.PublishToRMQ>());
builder.Services.AddScoped<AxPeg.Services.Peg.IPegAmendmentStore>(sp => sp.GetRequiredService<AxPeg.Services.Peg.AxAmend>());
builder.Services.AddScoped<AxPeg.Services.Interfaces.IAxPegEngine, AxPeg.Services.Peg.AxPegEngine>();
// ARM's AppSettings.ini reader (app connections, schema names), used by AxExtend.
builder.Services.AddSingleton<ARMCommon.Interface.IAppSettingsService, ARMCommon.Services.AppSettingsService>();
builder.Services.AddSingleton<ARMCommon.Interface.IAppSettingsHelper, ARMCommon.Helpers.AppSettingsHelper>();
// Session check (uASBCommonObj: ValidateSessionForMob) against the AxAuth ARM session in Redis.
builder.Services.AddScoped<AxPeg.Services.PegRest.IAsbSession, AxPeg.Services.PegRest.AsbCommonObj>();
builder.Services.AddScoped<AxPeg.Services.PegRest.IStompPublisher, AxPeg.Services.PegRest.StompPublisher>();
builder.Services.AddScoped<AxPeg.Services.PegRest.AsbPegRestEngine>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient();

// AxAuth's bearer token, validated as ARM's AxTstructData does (Jwt section shared with ARM).
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
{
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ValidIssuer = builder.Configuration["Jwt:Issuer"],
        ValidAudience = builder.Configuration["Jwt:Audience"],
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(builder.Configuration["Jwt:Key"]
            ?? throw new InvalidOperationException("Jwt:Key is not configured.")))
    };
});
builder.Services.AddAuthorization();

builder.Services.AddControllers();
// Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.AddSecurityDefinition("Bearer", new Microsoft.OpenApi.Models.OpenApiSecurityScheme
    {
        Type = Microsoft.OpenApi.Models.SecuritySchemeType.Http, Scheme = "bearer", BearerFormat = "JWT"
    });
    c.AddSecurityRequirement(new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
    {
        [new Microsoft.OpenApi.Models.OpenApiSecurityScheme
        {
            Reference = new Microsoft.OpenApi.Models.OpenApiReference { Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme, Id = "Bearer" }
        }] = Array.Empty<string>()
    });
});

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// One line per request (method, path, status, time), at Information.
app.UseSerilogRequestLogging();

app.UseMiddleware<GlobalExceptionMiddleware>();

app.UseHttpsRedirection();

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

try
{
    Log.Information("Starting Web Host...");
    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Host terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}

public partial class Program { }
