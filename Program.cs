using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.EntityFrameworkCore;
using TengriTrails.Database;
using TengriTrails.Services;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddRazorPages();
builder.Services.AddSingleton<ITextCatalog, JsonTextCatalog>();
builder.Services.AddSingleton<TourSeedCatalog>();
builder.Services.AddScoped<TourCatalog>();
builder.Services.AddScoped<BookingService>();
builder.Services.AddSingleton<TourImageResolver>();
builder.Services.Configure<TelegramOptions>(builder.Configuration.GetSection("Telegram"));
builder.Services.AddHttpClient<TelegramClient>(client => client.Timeout = TimeSpan.FromSeconds(60));

builder.Services.AddAuthentication(options =>
{
    options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = GoogleDefaults.AuthenticationScheme;
})
.AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options =>
{
    options.LoginPath = "/auth/google";
    options.LogoutPath = "/auth/logout";
    options.Cookie.Name = "tengri-auth";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.SlidingExpiration = true;
    options.ExpireTimeSpan = TimeSpan.FromDays(30);
});

var googleClientId = builder.Configuration["Authentication:Google:ClientId"];
var googleClientSecret = builder.Configuration["Authentication:Google:ClientSecret"];
if (!string.IsNullOrWhiteSpace(googleClientId) && !string.IsNullOrWhiteSpace(googleClientSecret))
{
    builder.Services.AddAuthentication()
        .AddGoogle(GoogleDefaults.AuthenticationScheme, options =>
        {
            options.ClientId = googleClientId;
            options.ClientSecret = googleClientSecret;
            options.CallbackPath = "/signin-google";
            options.Scope.Add("profile");
            options.SaveTokens = true;
            options.Events.OnCreatingTicket = async context =>
            {
                var subject = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
                var email = context.Principal?.FindFirstValue(ClaimTypes.Email);
                if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(email))
                    return;

                var name = context.Principal?.FindFirstValue(ClaimTypes.Name);
                var picture = context.Principal?.FindFirst("picture")?.Value
                    ?? context.Principal?.FindFirst("urn:google:picture")?.Value;
                var db = context.HttpContext.RequestServices.GetRequiredService<TengriDbContext>();
                var now = DateTime.UtcNow;
                var user = await db.Users.FirstOrDefaultAsync(item => item.GoogleSubject == subject);
                if (user is null)
                {
                    user = await db.Users.FirstOrDefaultAsync(item => item.Email == email);
                    if (user is null)
                    {
                        user = new UserEntity
                        {
                            GoogleSubject = subject,
                            Email = email,
                            CreatedAtUtc = now
                        };
                        db.Users.Add(user);
                    }
                    else
                    {
                        user.GoogleSubject = subject;
                    }
                }

                user.Email = email;
                user.Name = name;
                user.PictureUrl = picture;
                user.UpdatedAtUtc = now;
                await db.SaveChangesAsync();
            };
        });
}

// Enum (например, статус брони) отдаём строкой: "Confirmed", а не числом 2
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

var databaseProvider = builder.Configuration["Database:Provider"] ?? "Sqlite";
var connectionString = builder.Configuration.GetConnectionString(databaseProvider)
    ?? throw new InvalidOperationException($"Connection string for database provider '{databaseProvider}' is missing.");

if (databaseProvider.Equals("Sqlite", StringComparison.OrdinalIgnoreCase))
{
    var sqlite = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(connectionString);
    if (!Path.IsPathRooted(sqlite.DataSource))
        sqlite.DataSource = Path.Combine(builder.Environment.ContentRootPath, sqlite.DataSource);
    builder.Services.AddDbContext<TengriDbContext>(options => options.UseSqlite(sqlite.ToString()));
}
else if (databaseProvider.Equals("Postgres", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddDbContext<TengriDbContext>(options => options.UseNpgsql(connectionString));
}
else
{
    throw new InvalidOperationException($"Unsupported database provider '{databaseProvider}'. Use Sqlite or Postgres.");
}

builder.Services.AddHostedService<DatabaseInitializer>();
builder.Services.AddHostedService<BookingExpirationService>();
builder.Services.AddHostedService<TelegramBotService>();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    // new() без имени типа: так код не зависит от версии Microsoft.OpenApi
    c.SwaggerDoc("v1", new()
    {
        Title = "Tengri Trails API",
        Version = "v1",
        Description = "API сайта Tengri Trails: туры, регионы, вылеты и бронирования. " +
                      "Поддерживаемые языки (параметр lang): ky, ru, en, es, fr, zh."
    });
});

var app = builder.Build();

// Swagger включён и на Render (без проверки IsDevelopment).
// Должен стоять до UseRouting, чтобы /swagger не перехватывала страница /{lang}.
app.UseSwagger();
app.UseSwaggerUI(c => c.SwaggerEndpoint("/swagger/v1/swagger.json", "Tengri Trails API v1"));

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

var supportedLanguages = new[] { "ky", "ru", "en", "es", "fr", "zh" };

app.MapGet("/", (HttpContext context) =>
{
    var remembered = context.Request.Cookies["tengri-lang"];
    var browser = context.Request.Headers["Accept-Language"].ToString()
        .Split(',', StringSplitOptions.RemoveEmptyEntries)
        .Select(value => value.Split(';')[0].Split('-')[0].ToLowerInvariant())
        .FirstOrDefault(supportedLanguages.Contains);
    var language = supportedLanguages.Contains(remembered) ? remembered : browser ?? "en";
    return Results.Redirect($"/{language}");
}).ExcludeFromDescription(); // это редирект на страницу сайта, в API-документации он не нужен

app.MapGet("/auth/google", async (HttpContext context, string? returnUrl) =>
{
    var configuration = context.RequestServices.GetRequiredService<IConfiguration>();
    var clientId = configuration["Authentication:Google:ClientId"];
    var clientSecret = configuration["Authentication:Google:ClientSecret"];
    if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
        return Results.Redirect($"{GetSafeReturnUrl(context, returnUrl)}?auth=google-not-configured");

    var redirectUrl = GetSafeReturnUrl(context, returnUrl);
    var properties = new AuthenticationProperties { RedirectUri = redirectUrl };
    await context.ChallengeAsync(GoogleDefaults.AuthenticationScheme, properties);
    return Results.Empty;
}).ExcludeFromDescription();

app.MapPost("/auth/logout", async (HttpContext context, string? returnUrl) =>
{
    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Redirect(GetSafeReturnUrl(context, returnUrl));
}).ExcludeFromDescription();

app.MapGet("/healthz", () => Results.Ok("ok"))
   .WithTags("System")
   .WithSummary("Проверка работоспособности сервиса")
   .WithDescription("Возвращает строку ok, если сервис запущен. Используется Render для health check.")
   .Produces<string>(StatusCodes.Status200OK);

// ---------- API ----------

app.MapGet("/api/tours", async (string? lang, TengriDbContext db) =>
{
    var language = lang ?? "en";
    if (!supportedLanguages.Contains(language))
        return Results.BadRequest(new ErrorResponse($"Unsupported language '{language}'. Use: ky, ru, en, es, fr, zh."));

    var tours = await db.TourTranslations
        .AsNoTracking()
        .Where(t => t.Language == language)
        .Select(t => new TourListItem(t.TourId, t.Slug, t.Name, t.ShortDescription))
        .ToListAsync();
    return Results.Ok(tours);
})
.WithTags("Tours")
.WithSummary("Список туров на выбранном языке")
.WithDescription("Query-параметр lang: ky, ru, en, es, fr, zh. Если не указан, используется en.")
.Produces<List<TourListItem>>(StatusCodes.Status200OK)
.Produces<ErrorResponse>(StatusCodes.Status400BadRequest);

app.MapGet("/api/tours/{slug}", async (string slug, string? lang, TengriDbContext db) =>
{
    var language = lang ?? "en";
    if (!supportedLanguages.Contains(language))
        return Results.BadRequest(new ErrorResponse($"Unsupported language '{language}'. Use: ky, ru, en, es, fr, zh."));

    var tour = await db.TourTranslations
        .AsNoTracking()
        .Where(t => t.Language == language && t.Slug == slug)
        .Select(t => new TourDetails(t.TourId, t.Slug, t.Name, t.ShortDescription, t.FullDescription))
        .FirstOrDefaultAsync();
    return tour is null ? Results.NotFound() : Results.Ok(tour);
})
.WithTags("Tours")
.WithSummary("Получить тур по slug")
.WithDescription("slug: короткий идентификатор тура из URL страницы. Slug зависит от языка, " +
                 "поэтому тур ищется по паре slug + lang (по умолчанию en).")
.Produces<TourDetails>(StatusCodes.Status200OK)
.Produces<ErrorResponse>(StatusCodes.Status400BadRequest)
.Produces(StatusCodes.Status404NotFound);

app.MapGet("/api/regions", async (TengriDbContext db) =>
{
    var regions = await db.Regions
        .AsNoTracking()
        .Select(r => new RegionItem(r.Id, r.Code, r.NameKy, r.NameRu, r.NameEn, r.NameEs, r.NameFr, r.NameZh))
        .ToListAsync();
    return Results.Ok(regions);
})
.WithTags("Regions")
.WithSummary("Список регионов")
.WithDescription("Все регионы с названиями на шести языках (NameKy, NameRu, NameEn, NameEs, NameFr, NameZh).")
.Produces<List<RegionItem>>(StatusCodes.Status200OK);

app.MapGet("/api/departures", async (TengriDbContext db) =>
{
    var departures = await db.Departures
        .AsNoTracking()
        .Select(d => new DepartureItem(
            d.Id, d.TourId, d.StartAtUtc, d.MeetingPlace,
            d.PricePerPersonKgs, d.SeatsTotal, d.SeatsTaken, d.Guide))
        .ToListAsync();
    return Results.Ok(departures);
})
.WithTags("Departures")
.WithSummary("Список вылетов (отправлений)")
.WithDescription("Все даты отправления туров: время старта (UTC), место встречи, цена за человека в сомах и количество мест.")
.Produces<List<DepartureItem>>(StatusCodes.Status200OK);

app.MapGet("/api/bookings/{id:long}", async (long id, TengriDbContext db) =>
{
    var booking = await db.Bookings
        .AsNoTracking()
        .Where(b => b.Id == id)
        .Select(b => new BookingInfo(
            b.Id, b.BookingNumber, b.DepartureId, b.Adults, b.Children,
            b.TotalAmountKgs, b.Status, b.ReservedUntilUtc))
        .FirstOrDefaultAsync();
    return booking is null ? Results.NotFound() : Results.Ok(booking);
})
.WithTags("Bookings")
.WithSummary("Получить бронирование по ID")
.WithDescription("id: числовой идентификатор бронирования. Личные данные клиента (имя, email, телефон) не возвращаются.")
.Produces<BookingInfo>(StatusCodes.Status200OK)
.Produces(StatusCodes.Status404NotFound);

static string GetSafeReturnUrl(HttpContext context, string? returnUrl)
{
    var supportedLanguages = new[] { "ky", "ru", "en", "es", "fr", "zh" };
    if (!string.IsNullOrWhiteSpace(returnUrl)
        && Uri.TryCreate(returnUrl, UriKind.Relative, out _)
        && returnUrl.StartsWith('/') && !returnUrl.StartsWith("//", StringComparison.Ordinal)
        && supportedLanguages.Contains(returnUrl.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()))
        return returnUrl;

    var remembered = context.Request.Cookies["tengri-lang"];
    return supportedLanguages.Contains(remembered) ? $"/{remembered}" : "/en";
}


app.MapRazorPages();
app.Run();

// ---------- Модели ответов (по ним Swagger показывает поля) ----------

record ErrorResponse(string Error);

record TourListItem(int TourId, string Slug, string Name, string ShortDescription);

record TourDetails(int TourId, string Slug, string Name, string ShortDescription, string FullDescription);

record RegionItem(int Id, string Code, string NameKy, string NameRu, string NameEn, string NameEs, string NameFr, string NameZh);

record DepartureItem(
    string Id, int TourId, DateTime StartAtUtc, string MeetingPlace,
    decimal PricePerPersonKgs, int SeatsTotal, int SeatsTaken, string? Guide);

record BookingInfo(
    long Id, string? BookingNumber, string DepartureId, int Adults, int Children,
    decimal TotalAmountKgs, BookingStatus Status, DateTime ReservedUntilUtc);