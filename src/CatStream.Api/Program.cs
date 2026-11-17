using System.Text.Json;
using CatStream.Api;
using Npgsql;

BindAddress.ApplyProcessDefault();

var builder = WebApplication.CreateBuilder(args.Where(arg => !string.Equals(arg, "migrate", StringComparison.OrdinalIgnoreCase)).ToArray());
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(options =>
{
    options.IncludeScopes = false;
    options.UseUtcTimestamp = true;
    options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ ";
    options.JsonWriterOptions = new JsonWriterOptions { Indented = false };
});

var settings = CatStreamSettings.Load(builder.Configuration);
if (PushSchema.IsMigrateCommand(args) || settings.MigrateOnStartup)
{
    if (settings.ConnectionString is null)
    {
        throw new InvalidOperationException("DATABASE_URL is required to migrate.");
    }

    await using (var migrateSource = NpgsqlDataSource.Create(settings.ConnectionString))
    {
        await PushSchema.ApplyAsync(migrateSource);
    }

    if (PushSchema.IsMigrateCommand(args))
    {
        return;
    }
}

CatStreamServices.Add(builder, settings);
CatStreamAuthentication.Add(builder, settings);
builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);

var app = builder.Build();
CatStreamAuthentication.LogMode(app, settings);
if (settings.ConnectionString is not null)
{
    await PushSchema.EnsureCorrectionsAsync(app.Services.GetRequiredService<NpgsqlDataSource>(), app.Logger);
}

CatStreamPipeline.Use(app, settings);
app.Run();

public partial class Program;
