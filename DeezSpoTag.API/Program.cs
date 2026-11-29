using DeezSpoTag.Services.Authentication;
using DeezSpoTag.Services.Extensions;
using DeezSpoTag.Services.Download;

var builder = WebApplication.CreateBuilder(args);

// Register services for dependency injection
builder.Services.AddSingleton<ILoginStorageService, LoginStorageService>();

// Register Deezer SDK services (DeezerApiClient removed - was just a wrapper)
builder.Services.AddSingleton<DeezSpoTag.Integrations.Deezer.DeezerSessionManager>(sp =>
    new DeezSpoTag.Integrations.Deezer.DeezerSessionManager(
        sp.GetRequiredService<ILogger<DeezSpoTag.Integrations.Deezer.DeezerSessionManager>>(),
        () => sp.GetRequiredService<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>().LoadSettings()));
builder.Services.AddSingleton<DeezSpoTag.Integrations.Deezer.DeezerApiService>();
builder.Services.AddSingleton<DeezSpoTag.Integrations.Deezer.DeezerGatewayService>();
builder.Services.AddSingleton<DeezSpoTag.Integrations.Deezer.DeezerClient>();
builder.Services.AddSingleton<DeezSpoTag.Services.Download.AuthenticatedDeezerService>();

// Register Settings service (handled in AddDownloadEngine -> AddDeezSpoTagQueue)


// Register DeezSpoTag services (download engine, crypto, etc.)
builder.Services.AddDeezSpoTagServices();
// Register the full download engine and deezspotag queue (object generator, queue, background worker)
builder.Services.AddDownloadEngine();
builder.Services.AddHttpClient();
// The API host writes downloaded tags too, so it must read the same effective
// vocabulary and spelling preferences as the web host rather than static defaults.
builder.Services.AddSingleton<DeezSpoTag.Services.Genre.PersonalGenreStore>();
builder.Services.AddSingleton<DeezSpoTag.Services.Genre.GenreNormalizationProvider>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DeezSpoTag.Services.Genre.GenreNormalizationProvider>());
builder.Services.AddSingleton<DeezSpoTag.API.Services.DeezSpoTagSearchProxyService>();

var frontendOrigin = Environment.GetEnvironmentVariable("DEEZSPOTAG_API_FRONTEND_ORIGIN");
if (string.IsNullOrWhiteSpace(frontendOrigin))
{
    frontendOrigin = "http://localhost:8668";
}

// Enable CORS for frontend
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend",
        policy => policy.WithOrigins(frontendOrigin)
                        .WithHeaders("Content-Type", "Authorization", "X-CSRF-TOKEN", "X-Requested-With")
                        .WithMethods("GET", "POST", "PUT", "DELETE", "OPTIONS")
                        .AllowCredentials());
});

// Add services to the container
builder.Services.AddControllers(options =>
{
    options.Filters.Add(new Microsoft.AspNetCore.Mvc.AutoValidateAntiforgeryTokenAttribute());
});
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-TOKEN";
});
builder.Services.AddSignalR();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddDistributedMemoryCache();
builder.Services.AddSession(options =>
{
    options.Cookie.HttpOnly = true;
    options.Cookie.IsEssential = true;
    options.IdleTimeout = TimeSpan.FromHours(12);
});

var app = builder.Build();

using (var startupScope = app.Services.CreateScope())
{
    var normalization = startupScope.ServiceProvider
        .GetRequiredService<DeezSpoTag.Services.Genre.GenreNormalizationProvider>();
    var settingsService = startupScope.ServiceProvider
        .GetRequiredService<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>();
    await normalization.MigrateAndPrimeAsync(
        settingsService.ReadLegacyGenreNormalizationForMigration(),
        app.Lifetime.ApplicationStopping);
}

// Use CORS
app.UseCors("AllowFrontend");

// Use session
app.UseSession();

// Configure the HTTP request pipeline
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}
else
{
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseAuthorization();
app.MapControllers();

Console.WriteLine("🚀 DeezSpoTag API is running!");
Console.WriteLine("📖 Swagger available at: /swagger");

await app.RunAsync();
