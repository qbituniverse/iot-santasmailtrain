using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Anthropic;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using NorthPole.Contracts;
using NorthPole.Hq;
using NorthPole.Hq.Cipher;
using NorthPole.Hq.House;
using NorthPole.Hq.Mail;
using NorthPole.Hq.Qr;
using NorthPole.Hq.Santa;
using NorthPole.Hq.Wishes;
using NorthPole.Messaging;

const long MaxPhotoBytes = 6 * 1024 * 1024;

var builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<HqOptions>(builder.Configuration.GetSection("NorthPole"));
var hq = builder.Configuration.GetSection("NorthPole").Get<HqOptions>() ?? new();

// The logs name each of the family by a tag, never by name, id or card code (see ChildTags).
var childTags = new ChildTags(hq.DataDirectory);
builder.Services.AddSingleton(childTags);
builder.Services.PostConfigure<HqOptions>(o => childTags.Tag(o.Family));

// ---- Messaging: embedded MQTT broker + link to the signal box ------------------------------------
// The broker listens on the Pi itself; LAN mode opens it to the network, only with a username and password.
builder.Services.AddNorthPoleMessaging(
    link =>
    {
        link.Host = hq.Mqtt.EmbeddedBroker ? "localhost" : hq.Mqtt.Host;
        link.Port = hq.Mqtt.Port;
        link.ClientId = "hq";
        link.Username = hq.Mqtt.Username;
        link.Password = hq.Mqtt.Password;
    },
    hq.Mqtt.EmbeddedBroker
        ? broker =>
        {
            broker.Port = hq.Mqtt.Port;
            broker.Lan = hq.Mqtt.Lan;
            broker.Username = hq.Mqtt.Username;
            broker.Password = hq.Mqtt.Password;
        }
        : null);

// ---- Santa: Claude (or the offline fallback), Piper voice ---------------------------------------
builder.Services.AddSingleton<OfflineSantaBrain>();
if (hq.Santa.Brain == BrainMode.Claude)
{
    builder.Services.AddSingleton(_ => string.IsNullOrWhiteSpace(hq.Santa.ApiKey)
        ? new AnthropicClient() // reads ANTHROPIC_API_KEY
        : new AnthropicClient { ApiKey = hq.Santa.ApiKey });
    builder.Services.AddSingleton<ISantaBrain, ClaudeSantaBrain>();
}
else
{
    builder.Services.AddSingleton<ISantaBrain>(sp => sp.GetRequiredService<OfflineSantaBrain>());
}
builder.Services.AddHttpClient<SantaVoice>(http => http.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddHttpClient<ScenarioVoice>(http => http.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<ScenarioUsage>();
builder.Services.AddSingleton<StationSpeaker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<StationSpeaker>());

// ---- Wishes, family, QR cards, the mail train ----------------------------------------------------
builder.Services.AddSingleton<WishStore>();
builder.Services.AddSingleton<FamilyService>();
builder.Services.AddSingleton<QrCards>();
builder.Services.AddSingleton<MailTrainClient>();
builder.Services.AddSingleton<TrainSounds>();
builder.Services.AddSingleton<SantaLines>();
builder.Services.AddSingleton<MailboxGreeting>();
builder.Services.AddSingleton<StandbySettings>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<StandbySettings>());
builder.Services.AddSingleton<WishPipeline>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<WishPipeline>());
builder.Services.AddSingleton<PiPower>();

// ---- The Elf Cipher: the train's Advent job, a puzzle card a day ------------------------------------
builder.Services.AddSingleton<CipherStore>();
builder.Services.AddSingleton<CipherWriter>();
builder.Services.AddSingleton<CipherService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<CipherService>());

// ---- Idle surprises: carols, jokes, the weather and more, while nothing else is happening ----------------------
builder.Services.AddHttpClient<Weather>(http => http.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddSingleton<ChristmasTrivia>();
builder.Services.AddSingleton<IdleSurprises>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<IdleSurprises>());
builder.Services.AddSingleton<SleepMode>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SleepMode>());

// ---- Ask Santa: "Hello Santa" at the station, Santa's ears on the Pi, and a chat with Claude ----------------------
builder.Services.AddSingleton<SantaChat>();
builder.Services.AddSingleton<AskSanta>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AskSanta>());
builder.Services.AddSingleton<QuizWriter>();
builder.Services.AddSingleton<SantaQuiz>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SantaQuiz>());

// ---- The house joins in: lamps and plugs on the IKEA hub, for the runs, Santa's voice and Ask Santa ------------------
builder.Services.AddSingleton<DirigeraHub>();
builder.Services.AddSingleton<HouseLights>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<HouseLights>());

// ---- Parents' dashboard: PIN → cookie, and a rate limit so small fingers can't brute-force it ----
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.Cookie.Name = "elves";
        o.Cookie.SameSite = SameSiteMode.Strict;
        o.ExpireTimeSpan = TimeSpan.FromDays(60);
        o.Events.OnRedirectToLogin = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
    });
builder.Services.AddAuthorization();
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddFixedWindowLimiter("pin", w =>
    {
        w.PermitLimit = 5;
        w.Window = TimeSpan.FromMinutes(5);
        w.QueueLimit = 0;
    });
});
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = MaxPhotoBytes + 64 * 1024);
builder.Services.ConfigureHttpJsonOptions(o =>
{
    foreach (var converter in NorthPoleJson.Options.Converters) o.SerializerOptions.Converters.Add(converter);
});

var app = builder.Build();

if (hq.Elves.Pin == "1225")
    app.Logger.LogWarning("The elves' PIN is still 1225. Change NorthPole:Elves:Pin before the kids guess it!");
if (hq.Family.Count == 0)
    app.Logger.LogWarning("No children configured. Add them under NorthPole:Family in appsettings.json");

// The train's sounds on Santa's speakers follow every run from here on.
app.Services.GetRequiredService<TrainSounds>();
app.Services.GetRequiredService<SantaLines>(); // listens for a letter's train getting home

app.UseDefaultFiles();
// Browsers ask for a fresher copy every time (a quick 304 on the home Wi-Fi), so after an update a phone never mixes
// a new page with an old script it kept.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
});
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

// =================================================================================================
// Kids: scan the QR card → /W/{code} → the wish page
// =================================================================================================

app.MapGet("/w/{code}", (string code, FamilyService family, IWebHostEnvironment env) =>
    family.FindByCode(code) is null
        ? Results.Redirect("/")
        : Results.File(Path.Combine(env.WebRootPath, "wish.html"), "text/html; charset=utf-8"));

var kid = app.MapGroup("/api/kid/{code}");

kid.MapGet("", (string code, FamilyService family, WishStore store, IOptions<HqOptions> o, MailboxGreeting greeting,
    CipherService cipher, SleepMode sleep) =>
{
    if (family.FindByCode(code) is not { } child) return Results.NotFound();
    var today = Calendar.Today;
    // The post office's hours: closed after the mail season, and on the cipher's mornings. The Elf's card is a grown-up's
    // demo card, so it keeps posting whatever the hour. In sleep mode it's closed for everyone, the Elf's card too.
    var (mailOpen, mailNote) = sleep.Note is { } asleep ? (false, asleep)
        : child.UnlimitedWishes ? (true, null) : cipher.Mail(DateTime.Now);
    if (mailOpen) _ = greeting.PrepareAsync(child); // today's hello at the mailbox, ready before the letter is written
    var wishes = store.Query(ws => ws.Where(w => w.ChildId == child.Id).OrderByDescending(w => w.CreatedAt).Select(KidWishView.From));
    var sentToday = wishes.Count(w => w.Day == today);
    var allowed = child.UnlimitedWishes ? int.MaxValue : o.Value.WishesPerDay + family.ExtraWishesToday(child.Id, today);
    var latest = wishes.FirstOrDefault();

    return Results.Ok(new KidHome(
        child.Name,
        Calendar.DayLabel(today),
        Calendar.Countdown(today, o.Value.PresentsOn),
        mailOpen && sentToday < allowed && latest is not { IsFinal: false },
        latest,
        wishes.Skip(1).Take(10).ToList(),
        mailNote));
});

kid.MapPost("/wish", async (string code, HttpRequest request, FamilyService family, WishStore store,
    WishPipeline pipeline, CipherService cipher, SleepMode sleep, IOptions<HqOptions> o, CancellationToken ct) =>
{
    if (family.FindByCode(code) is not { } child) return Results.NotFound();
    if (sleep.Note is { } asleep) return Results.Conflict(new { error = asleep });
    if (!child.UnlimitedWishes && cipher.Mail(DateTime.Now) is (false, var closed))
        return Results.Conflict(new { error = closed });

    var form = await request.ReadFormAsync(ct);
    var text = (form["text"].ToString() ?? "").Trim();
    if (text.Length is 0 or > 1000)
        return Results.BadRequest(new { error = "Write your wish first (up to 1000 letters)." });

    var today = Calendar.Today;
    var allowed = child.UnlimitedWishes ? int.MaxValue : o.Value.WishesPerDay + family.ExtraWishesToday(child.Id, today);
    var sentToday = store.Query(ws => ws.Where(w => w.ChildId == child.Id && w.Day == today)).Count;
    if (sentToday >= allowed)
        return Results.Conflict(new { error = "You've already sent today's wish. Santa will be waiting for tomorrow's!" });

    // The wish page's switch: read the reply out loud at the station, unless the child turned it off.
    var announce = !string.Equals(form["announce"].ToString(), "false", StringComparison.OrdinalIgnoreCase);
    var wish = new Wish { ChildId = child.Id, ChildName = child.Name, Day = today, Text = text, Announce = announce };
    wish.AddEvent("mailbox", "Your letter is in the mailbox!");

    if (form.Files.GetFile("photo") is { Length: > 0 } photo)
    {
        if (photo.Length > MaxPhotoBytes || photo.ContentType is not ("image/jpeg" or "image/png"))
            return Results.BadRequest(new { error = "That picture is too big for the mail train. Try a smaller one." });
        var ext = photo.ContentType == "image/png" ? ".png" : ".jpg";
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(o.Value.DataDirectory), "photos")).FullName;
        await using var file = File.Create(Path.Combine(dir, wish.Id + ext));
        await photo.CopyToAsync(file, ct);
        wish.PhotoFile = wish.Id + ext;
    }

    store.Add(wish);
    pipeline.Enqueue(wish.Id);
    return Results.Ok(new { wishId = wish.Id });
});

// Live journey of one letter (Server-Sent Events): the page re-renders on every step.
app.MapGet("/api/wish/{id:guid}/events", IResult (Guid id, WishStore store, CancellationToken ct) =>
    store.Read(id, w => w) is null
        ? Results.NotFound()
        : TypedResults.ServerSentEvents(store.WatchAsync(id, KidWishView.From, v => v.IsFinal, ct), eventType: "wish"));

app.MapGet("/api/wish/{id:guid}/voice", (Guid id, WishStore store, SantaVoice voice) =>
{
    var file = store.Read(id, w => w.Status == WishStatus.Answered ? voice.PathOf(w.VoiceFile) : null);
    return file is not null && File.Exists(file) ? Results.File(file, "audio/wav") : Results.NotFound();
});

// The Elf Cipher on the wish page: the family's shared card, the password's letters so far, and the morning train. Any
// of the children's cards opens it, since they always solve together.
var kidCipher = kid.MapGroup("/cipher");
kidCipher.AddEndpointFilter(async (context, next) =>
    context.HttpContext.GetRouteValue("code") is string code
    && context.HttpContext.RequestServices.GetRequiredService<FamilyService>().FindByCode(code) is not null
        ? await next(context)
        : Results.NotFound());
kidCipher.MapGet("", (CipherService cipher) => cipher.KidView(DateTime.Now));
kidCipher.MapPost("/fetch", (CipherService cipher, SleepMode sleep) =>
    sleep.Asleep ? Results.Conflict(new { error = sleep.AllDay
        ? "Shh! The North Pole is asleep just now. The card can wait till later."
        : $"Shh! The North Pole is asleep until {sleep.To}. The card can wait till then." })
    : cipher.StartFetch() is { } why ? Results.Conflict(new { error = why }) : Results.Accepted());
kidCipher.MapPost("/{day:int}/answer", (int day, AnswerRequest body, CipherService cipher) =>
    cipher.Answer(day, body.Answer) is { } result ? Results.Ok(result) : Results.NotFound());
kidCipher.MapPost("/{day:int}/hint", (int day, CipherService cipher) =>
    cipher.Hint(day) is { } hint ? Results.Ok(new { hint }) : Results.NotFound());
kidCipher.MapPost("/{day:int}/bonus", (int day, AnswerRequest body, CipherService cipher) =>
    cipher.Bonus(day, body.Answer) is { } result ? Results.Ok(result) : Results.NotFound());

// =================================================================================================
// Elves (parents): PIN-protected dashboard, QR cards, LEGO mosaic plans, train controls
// =================================================================================================

app.MapGet("/elves", () => Results.Redirect("/elves.html"));
app.MapGet("/cards", () => Results.Redirect("/cards.html"));
app.MapGet("/cipher", () => Results.Redirect("/cipher.html"));
// Which of the optional jobs are on, for the elves' pages' menu: nothing secret, so no PIN.
app.MapGet("/api/features", (CipherService cipher) => new { cipher = cipher.Enabled });

app.MapPost("/api/elves/login", async (LoginRequest login, HttpContext ctx, IOptions<HqOptions> o) =>
{
    var ok = CryptographicOperations.FixedTimeEquals(
        Encoding.UTF8.GetBytes(login.Pin ?? ""), Encoding.UTF8.GetBytes(o.Value.Elves.Pin));
    if (!ok) return Results.Unauthorized();

    var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "elf")], CookieAuthenticationDefaults.AuthenticationScheme);
    await ctx.SignInAsync(new ClaimsPrincipal(identity));
    return Results.Ok();
}).RequireRateLimiting("pin");

var elves = app.MapGroup("/api/elves").RequireAuthorization();

elves.MapGet("/wishes", (WishStore store) =>
    store.Query(ws => ws.OrderByDescending(w => w.CreatedAt).Select(ElfWishView.From)));

elves.MapGet("/wishes/{id:guid}/photo", (Guid id, WishStore store, IOptions<HqOptions> o) =>
{
    var file = store.Read(id, w => w.PhotoFile);
    var path = file is null ? null : Path.Combine(Path.GetFullPath(o.Value.DataDirectory), "photos", file);
    return path is not null && File.Exists(path)
        ? Results.File(path, path.EndsWith(".png") ? "image/png" : "image/jpeg")
        : Results.NotFound();
});

elves.MapPost("/wishes/{id:guid}/gifts/{index:int}", (Guid id, int index, BoughtRequest body, WishStore store) =>
    store.Update(id, w =>
    {
        if (index >= 0 && index < w.Bought.Count) w.Bought[index] = body.Bought;
    }) ? Results.Ok() : Results.NotFound());

elves.MapPost("/wishes/{id:guid}/replay", (Guid id, WishStore store, SantaVoice voice) =>
{
    var played = store.Read(id, w => w.VoiceFile is null ? null : new { w.VoiceFile, w.ChildName, w.DeliveredByReindeer });
    if (played is null) return Results.NotFound();
    _ = voice.PlayOnStationAsync(played.VoiceFile, $"{played.ChildName}'s letter", CancellationToken.None,
        byReindeer: played.DeliveredByReindeer);
    return Results.Ok();
});

// A grown-up deletes a letter: its gift ideas leave the shopping list with it, and its drawing and Santa's recording go
// too. Not while it's still on its way to Santa.
elves.MapDelete("/wishes/{id:guid}", (Guid id, WishStore store, SantaVoice voice, IOptions<HqOptions> o) =>
{
    var (found, removed, photo, voiceFile) = store.Remove(id);
    if (!found) return Results.NotFound();
    if (!removed)
        return Results.Conflict(new { detail = "That letter is still on its way to Santa. Try again once he has answered." });
    DeleteQuietly(photo is null ? null : Path.Combine(Path.GetFullPath(o.Value.DataDirectory), "photos", Path.GetFileName(photo)));
    DeleteQuietly(voice.PathOf(voiceFile));
    return Results.NoContent();
});

// Santa's speakers: whether their sound card is plugged in and since when, its volume, and what Santa is saying, with
// the Pi's clock for the timer.
elves.MapGet("/speaker", (StationSpeaker speaker) => new { state = speaker.State, now = DateTimeOffset.Now });

// The dashboard's volume slider, 0 to 100: set on the card now, and again whenever it's plugged back in.
elves.MapPost("/speaker/volume", async (int percent, StationSpeaker speaker, CancellationToken ct) =>
{
    if (percent is < 0 or > 100) return Results.BadRequest("percent must be 0 to 100");
    return await speaker.SetVolumeAsync(percent, ct)
        ? Results.Ok()
        : Results.Problem("Saved, but the speakers' sound card isn't there to set it on: it's set when they're plugged in.", statusCode: 503);
});

// The speakers switch: off, nothing plays at the station (letters, the train's sounds, the surprises) until it's on again.
elves.MapPost("/speaker/on", async (bool on, StationSpeaker speaker, CancellationToken ct) =>
{
    await speaker.SetOnAsync(on, ct);
    return Results.Ok(new { state = speaker.State, now = DateTimeOffset.Now });
});

// Ask Santa, the Microphone part of the workshop's Santa's voice and ears: the microphone's switch, Talk to Santa, End
// chat, and the questions with Santa's answers. The microphone has no hours: a from or to that a page open from before
// still sends is ignored, and a POST without on changes nothing.
elves.MapGet("/ask-santa", (AskSanta ask) => ask.View());
elves.MapPost("/ask-santa", (bool? on, AskSanta ask) =>
{
    if (on is { } switchedOn) ask.Set(switchedOn);
    return Results.Ok(ask.View());
});
elves.MapPost("/ask-santa/talk", (AskSanta ask) =>
    ask.Talk() is { } why ? Results.Conflict(new { error = why }) : Results.Ok(ask.View()));
elves.MapPost("/ask-santa/end", (AskSanta ask) =>
{
    ask.Interrupt("an elf ended it on the dashboard");
    return Results.Ok(ask.View());
});

// Santa's quiz, in the workshop's Family fun: Start, End, the buttons while it plays, the next quiz to read,
// change or swap a question in, and the quizzes played.
elves.MapGet("/quiz", (SantaQuiz quiz) => quiz.View());
elves.MapPost("/quiz/start", (SantaQuiz quiz) =>
    quiz.Start(byVoice: false) is { } why ? Results.Conflict(new { error = why }) : Results.Ok(quiz.View()));
elves.MapPost("/quiz/end", (SantaQuiz quiz) =>
{
    quiz.End();
    return Results.Ok(quiz.View());
});
elves.MapPost("/quiz/control/{control}", (QuizControl control, SantaQuiz quiz) =>
    quiz.Control(control) is { } why ? Results.Conflict(new { error = why }) : Results.Ok(quiz.View()));
elves.MapPost("/quiz/next/rewrite", (SantaQuiz quiz) =>
    quiz.Rewrite() is { } why ? Results.Conflict(new { error = why }) : Results.Ok(quiz.View()));
elves.MapPost("/quiz/next/{round:int}/{question:int}", (int round, int question, QuizEdit body, SantaQuiz quiz) =>
    quiz.Edit(round, question, body) is { } why ? Results.BadRequest(new { error = why }) : Results.Ok(quiz.View()));
elves.MapPost("/quiz/next/{round:int}/{question:int}/swap", async (int round, int question, SantaQuiz quiz, CancellationToken ct) =>
    await quiz.SwapAsync(round, question, ct) is { } why ? Results.Conflict(new { error = why }) : Results.Ok(quiz.View()));

// The idle surprises' own volume slider, 0 to 100: used from the next surprise, the train's spins included.
elves.MapPost("/speaker/idle-volume", (int percent, StationSpeaker speaker) =>
{
    if (percent is < 0 or > 100) return Results.BadRequest("percent must be 0 to 100");
    speaker.SetIdleVolume(percent);
    return Results.Ok();
});

// The standby slider: minutes with nothing happening before the train sleeps. 0 never.
// Idle surprises: on or off, the "All day (24h)" switch (?allDay=true), when the next ones are due, and "Try one now"
// (?kind=music, trivia, weather... or none for any).
elves.MapGet("/surprises", (IdleSurprises surprises) => surprises.View());
elves.MapPost("/surprises", (bool? on, bool? allDay, IdleSurprises surprises) =>
{
    if (on is { } enabled) surprises.SetEnabled(enabled);
    if (allDay is { } always) surprises.SetAllDay(always);
    return Results.Ok(surprises.View());
});
elves.MapPost("/surprises/try", async (SurpriseKind? kind, IdleSurprises surprises, CancellationToken ct) =>
    await surprises.TryAsync(kind, ct) is { } why ? Results.Conflict(new { error = why }) : Results.Ok(surprises.View()));
// Their hours, HH:mm, and the town for the weather report (empty goes back to the settings' home).
elves.MapPost("/surprises/hours", (string from, string to, IdleSurprises surprises) =>
    surprises.SetHours(from, to) is { } why ? Results.BadRequest(new { error = why }) : Results.Ok(surprises.View()));
elves.MapPost("/surprises/home", async (HomeRequest body, IdleSurprises surprises, CancellationToken ct) =>
    await surprises.SetHomeAsync(body.Town, ct) is { } why ? Results.BadRequest(new { error = why }) : Results.Ok(surprises.View()));

// Sleep mode, under Power and night in the workshop: on or off, its hours, whether the train stays connected through
// it, and the "All day (24h)" switch (?allDay=true).
elves.MapGet("/sleep", (SleepMode sleep) => sleep.View());
elves.MapPost("/sleep", async (bool? on, string? from, string? to, bool? keepTrain, bool? allDay, SleepMode sleep) =>
    await sleep.SetAsync(on, from, to, keepTrain, allDay) is { } why ? Results.BadRequest(new { error = why }) : Results.Ok(sleep.View()));

// The House lights drawer: the hub, the House joins in and Dim for Santa switches, and each lamp and plug with its
// choices; a blink to find one, a switch for an allowed one, and a try of the run's lights without the train.
elves.MapGet("/house", (HouseLights house, CancellationToken ct) => house.ViewAsync(ct));
elves.MapPost("/house", async (bool? on, bool? dimForSanta, HouseLights house, CancellationToken ct) =>
{
    house.Set(on, dimForSanta);
    return Results.Ok(await house.ViewAsync(ct));
});
elves.MapPost("/house/devices/{id}", async (string id, bool? allowed, RunPart? run, HouseLights house, CancellationToken ct) =>
    house.SetDevice(id, allowed, run) is { } why ? Results.BadRequest(new { error = why }) : Results.Ok(await house.ViewAsync(ct)));
elves.MapPost("/house/devices/{id}/switch", async (string id, bool on, HouseLights house, CancellationToken ct) =>
    await house.SwitchAsync(id, on, ct) is { } why ? Results.Conflict(new { error = why }) : Results.Ok(await house.ViewAsync(ct)));
elves.MapPost("/house/devices/{id}/blink", async (string id, HouseLights house, CancellationToken ct) =>
    await house.BlinkAsync(id, ct) is { } why ? Results.Conflict(new { error = why }) : Results.Ok());
elves.MapPost("/house/try", async (HouseLights house, CancellationToken ct) =>
    house.TryRun() is { } why ? Results.Conflict(new { error = why }) : Results.Ok(await house.ViewAsync(ct)));

elves.MapPost("/train/standby", async (int minutes, StandbySettings standby) =>
{
    if (minutes is < 0 or > StandbySettings.MostMinutes) return Results.BadRequest($"minutes must be 0 to {StandbySettings.MostMinutes}");
    await standby.SetTrainAsync(minutes);
    return Results.Ok();
});
// The low power dial (minutes standing idle before the lights go off, 0 never) and its two switches, each optional.
elves.MapPost("/train/low-power", async (int? minutes, bool? headlights, bool? statusLight, StandbySettings standby) =>
{
    if (minutes is < 0 or > StandbySettings.MostMinutes) return Results.BadRequest($"minutes must be 0 to {StandbySettings.MostMinutes}");
    await standby.SetLowPowerAsync(minutes, headlights, statusLight);
    return Results.Ok();
});

// The dashboard's speaker check: Santa says the elf's words, or his usual line, on his speakers; the answer says where,
// or why he couldn't.
elves.MapPost("/voice/test", async ([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] VoiceTestRequest? request,
    SantaVoice voice, SleepMode sleep, StationSpeaker speakers, CancellationToken ct) =>
{
    if (sleep.Asleep)
        return Results.Problem($"sleep mode is on {sleep.UntilText}, so the speakers are turned down. " +
            "Turn it off under Power and night first.", statusCode: 409);
    if (speakers.Off)
        return Results.Problem("Santa's speakers are switched off. Switch them on first.", statusCode: 409);
    var test = await voice.TestStationAsync(request?.Text, ct);
    return test.Where is { } speaker ? Results.Ok(new { speaker }) : Results.Problem(test.Problem, statusCode: 503);
});

elves.MapPost("/children/{childId}/extra-wish", (string childId, FamilyService family) =>
{
    if (family.FindById(childId) is null) return Results.NotFound();
    family.GrantExtraWish(childId, Calendar.Today);
    return Results.Ok();
});

// Lost card: a new code for a child's card, or for the train driver's ("driver"); the old card stops working.
elves.MapPost("/children/{childId}/new-code", (string childId, FamilyService family) =>
    childId == "driver" ? Results.Ok(new { code = family.RegenerateDriverCode() })
    : family.FindById(childId) is null ? Results.NotFound()
    : Results.Ok(new { code = family.RegenerateCode(childId) }));

elves.MapGet("/cards", (FamilyService family, QrCards cards) =>
    family.Children.Select(c => cards.Build(c, family.CodeFor(c.Id))).Append(cards.BuildDriver(family.DriverCode)));

elves.MapGet("/train", TrainStatus);
// The run speed dial: the speed letters and test runs go at.
elves.MapPost("/train/speed", async (int value, StandbySettings settings) =>
{
    if (value is < StandbySettings.SlowestRunSpeed or > StandbySettings.FastestRunSpeed)
        return Results.BadRequest($"value must be {StandbySettings.SlowestRunSpeed} to {StandbySettings.FastestRunSpeed}");
    await settings.SetRunSpeedAsync(value);
    return Results.Ok();
});

// The reset speed dial: the speed Reset train, and the fetch before a letter, go back to the mailbox at.
elves.MapPost("/train/reset-speed", async (int value, StandbySettings settings) =>
{
    if (value is < StandbySettings.SlowestRunSpeed or > StandbySettings.FastestRunSpeed)
        return Results.BadRequest($"value must be {StandbySettings.SlowestRunSpeed} to {StandbySettings.FastestRunSpeed}");
    await settings.SetResetSpeedAsync(value);
    return Results.Ok();
});

// Train commands from the workshop. Reset train also puts the run and reset speeds back to their defaults; ?force=true
// sends the train round even when the signal box thinks it's at the mailbox already.
elves.MapPost("/train/{command}", async (TrainCommandKind command, int? speed, bool? force, MailTrainClient train,
    StandbySettings settings, SleepMode sleep) =>
{
    if (sleep.Asleep && command != TrainCommandKind.Stop) return Results.Conflict(new { error = SleepingTrain(sleep) });
    if (command is TrainCommandKind.Connect or TrainCommandKind.Disconnect)
        return await SetListening(command == TrainCommandKind.Connect, settings);
    if (command == TrainCommandKind.Reset) await settings.ResetSpeedsAsync();
    if (command == TrainCommandKind.DryRunOn && !settings.Listen) await settings.SetListenAsync(true); // a dry run listens
    return await SendTrainCommand(command, speed, train, force == true);
});

// The Pi drawer's health line: the Pi's temperature and whether it has had to slow down, from vcgencmd, and how long
// it has been up since its last boot.
elves.MapGet("/pi", (CancellationToken ct) => PiHealth.ReadAsync(ct));

// The Pi drawer: reboots or shuts down the whole Pi, with HQ, the signal box and Piper on it. 202 while it's on its
// way; the page then waits for HQ to come back, or says when the Pi is off.
elves.MapPost("/pi/{action}", async (PowerAction action, PiPower power, CancellationToken ct) =>
    !Enum.IsDefined(action)
        ? Results.NotFound()
        : await power.RequestAsync(action, ct) is { } why
            ? Results.Problem(why, statusCode: StatusCodes.Status503ServiceUnavailable)
            : Results.Accepted());

// =================================================================================================
// The train driver (/D/{code}, from its own QR card): the train's status, Connect and Disconnect, and the driver's
// controls, with no PIN: the card's code is the key, and a new code locks out an old card. Mail runs stay with the elves: no Test run here, and
// the signal box still caps the speed, won't drive during a run, and brakes if HQ goes quiet. Stop still works, as a
// brake should.
// =================================================================================================

TrainCommandKind[] driverCommands =
    [TrainCommandKind.Drive, TrainCommandKind.Stop, TrainCommandKind.LightsOn, TrainCommandKind.LightsOff,
     TrainCommandKind.Connect, TrainCommandKind.Disconnect, TrainCommandKind.DrivingOn, TrainCommandKind.DrivingOff];

app.MapGet("/d/{code}", (string code, FamilyService family, IWebHostEnvironment env) =>
    family.IsDriverCode(code)
        ? Results.File(Path.Combine(env.WebRootPath, "driver.html"), "text/html; charset=utf-8")
        : Results.Redirect("/"));
// An old driver card (before the cards had codes) opens the page too, which then says the card no longer works.
app.MapGet("/driver", (IWebHostEnvironment env) =>
    Results.File(Path.Combine(env.WebRootPath, "driver.html"), "text/html; charset=utf-8"));
var driver = app.MapGroup("/api/driver/{code}");
driver.AddEndpointFilter(async (context, next) =>
    context.HttpContext.GetRouteValue("code") is string code
    && context.HttpContext.RequestServices.GetRequiredService<FamilyService>().IsDriverCode(code)
        ? await next(context)
        : Results.NotFound()); // an old driver card
driver.MapGet("/train", TrainStatus);
driver.MapPost("/train/{command}", (TrainCommandKind command, int? speed, MailTrainClient train, SleepMode sleep,
    StandbySettings settings) =>
    !driverCommands.Contains(command) ? Task.FromResult(Results.StatusCode(StatusCodes.Status403Forbidden))
    : sleep.Asleep && command != TrainCommandKind.Stop ? Task.FromResult(Results.Conflict(new { error = SleepingTrain(sleep) }))
    : command is TrainCommandKind.Connect or TrainCommandKind.Disconnect
        ? SetListening(command == TrainCommandKind.Connect, settings)
        : SendTrainCommand(command, speed, train));

// The Elf Cipher's page in the workshop: the password, every card to read, change, redraft or hold, and a way to try it.
var elvesCipher = elves.MapGroup("/cipher");
elvesCipher.MapGet("", (CipherService cipher) => cipher.ElfView(DateTime.Now));
elvesCipher.MapPost("/password", (PasswordRequest body, CipherService cipher) =>
    cipher.SetPassword(body.Password) is { } why ? Results.BadRequest(new { detail = why }) : Results.Ok());
// Claude drafts every card that isn't written yet, in the background; the page follows along.
elvesCipher.MapPost("/draft", (CipherService cipher, CipherWriter writer) =>
    !writer.Available ? Results.Problem("Claude is off (Santa's brain isn't Claude), so the elves write the cards by hand.", statusCode: 503)
    : cipher.StartDraftingEmpty() ? Results.Accepted()
    : Results.Conflict(new { detail = "Claude is already drafting, or every card is written." }));
elvesCipher.MapPost("/{day:int}/draft", async (int day, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] DraftRequest? body,
    CipherService cipher, CipherWriter writer, CancellationToken ct) =>
{
    if (!writer.Available) return Results.Problem("Claude is off (Santa's brain isn't Claude).", statusCode: 503);
    if (day < 1 || day > cipher.Days) return Results.NotFound();
    try
    {
        await cipher.DraftAsync(day, body?.Note, ct);
        return Results.Ok();
    }
    catch (InvalidOperationException ex)
    {
        return Results.Conflict(new { detail = ex.Message });
    }
    catch (Exception ex) when (!ct.IsCancellationRequested)
    {
        return Results.Problem($"Claude couldn't draft it: {ex.Message}", statusCode: 502);
    }
});
elvesCipher.MapPut("/{day:int}", (int day, CipherService.CardEdit edit, CipherService cipher) =>
    cipher.Edit(day, edit) ? Results.Ok() : Results.NotFound());
elvesCipher.MapPost("/{day:int}/hold", (int day, HoldRequest body, CipherService cipher) =>
    cipher.Hold(day, body.Held) ? Results.Ok() : Results.NotFound());
// Sends the train for one card now, whatever its day: for trying the whole journey before December.
elvesCipher.MapPost("/{day:int}/send", (int day, CipherService cipher) =>
    cipher.StartFetch(day) is { } why ? Results.Conflict(new { detail = why }) : Results.Accepted());
elvesCipher.MapPost("/clear", (CipherService cipher) =>
{
    cipher.ClearProgress();
    return Results.Ok();
});

elves.MapGet("/summary", (WishStore store, FamilyService family, IOptions<HqOptions> o, MailboxGreeting greeting,
    ScenarioUsage cloudCalls, CipherService cipher, ChristmasTrivia trivia, AskSanta askSanta, SantaQuiz quiz) =>
{
    // What Claude has cost, counted here from each reply's token counts at list prices. The Pi's key is the only one
    // that should be in its Claude Console workspace, so these totals match it, give or take the rounding of prices.
    var read = store.Query(ws => ws.Where(w => w.Usage is not null).Select(w => (w.Day, Usage: w.Usage!)));
    var greetings = greeting.Usages(); // the elves' daily hellos at the mailbox count too
    var cipherDrafts = cipher.Usages(); // and the Elf Cipher's cards
    var jokes = trivia.Usages(); // and the idle surprises' daily jokes, facts and riddles
    var chats = askSanta.Usages(); // and Santa's answers in Ask Santa
    var quizzes = quiz.Usages(); // and the quiz: writing it, swapping questions, judging answers
    var all = read.Concat(greetings).Concat(cipherDrafts).Concat(jokes).Concat(chats).Concat(quizzes).ToList();
    var today = all.Where(r => r.Day == Calendar.Today).Select(r => r.Usage).ToList();
    var offline = store.Query(ws => ws.Where(w => w.Brain == "offline").Select(w => w.Id)).Count;
    var latestBrain = store.Query(ws => ws.Where(w => w.Brain is not null).OrderByDescending(w => w.CreatedAt)
        .Select(w => w.Brain!).Take(1)).FirstOrDefault();
    var key = string.IsNullOrWhiteSpace(o.Value.Santa.ApiKey)
        ? Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")
        : o.Value.Santa.ApiKey;
    var spend = all.Sum(r => r.Usage.EstimatedCostUsd);
    var count = store.Query(ws => ws.Select(w => w.Id)).Count;
    return new
    {
        wishes = count,
        claudeSpendUsd = Math.Round(spend, 4),
        claude = new
        {
            mode = o.Value.Santa.Brain.ToString(),
            model = o.Value.Santa.Model,
            // Only whether there is one: the key itself never leaves hq.env. setup.sh's placeholder doesn't count.
            keySet = !string.IsNullOrWhiteSpace(key) && !key.StartsWith("put-your", StringComparison.OrdinalIgnoreCase),
            letters = read.Count,
            offlineLetters = offline,
            greetings = greetings.Count,
            greetingsSpendUsd = Math.Round(greetings.Sum(g => g.Usage.EstimatedCostUsd), 4),
            cipherDrafts = cipherDrafts.Count,
            cipherSpendUsd = Math.Round(cipherDrafts.Sum(g => g.Usage.EstimatedCostUsd), 4),
            jokeBatches = jokes.Count,
            jokesSpendUsd = Math.Round(jokes.Sum(g => g.Usage.EstimatedCostUsd), 4),
            chatAnswers = chats.Count,
            chatSpendUsd = Math.Round(chats.Sum(g => g.Usage.EstimatedCostUsd), 4),
            quizCalls = quizzes.Count,
            quizSpendUsd = Math.Round(quizzes.Sum(g => g.Usage.EstimatedCostUsd), 4),
            latestBrain,
            inputTokens = all.Sum(r => r.Usage.InputTokens),
            outputTokens = all.Sum(r => r.Usage.OutputTokens),
            cacheReadTokens = all.Sum(r => r.Usage.CacheReadTokens),
            cacheWriteTokens = all.Sum(r => r.Usage.CacheWriteTokens),
            spendUsd = Math.Round(spend, 4),
            today = new
            {
                letters = read.Count(r => r.Day == Calendar.Today),
                tokens = today.Sum(u => u.InputTokens + u.OutputTokens + u.CacheReadTokens + u.CacheWriteTokens),
                spendUsd = Math.Round(today.Sum(u => u.EstimatedCostUsd), 4),
            },
        },
        scenario = ScenarioSummary(o.Value.Voice.Scenario, o.Value.Voice.Mode, cloudCalls.All()),
        children = family.Children.Select(c => new { c.Id, c.Name, c.Tag }),
        countFrom = CountFrom(o.Value.Elves.CountFrom),
    };
});

app.Run();

// Santa's cloud voice for the workshop's Costs drawer: whether it's his voice now and has its key, and his calls to
// Scenario, all and today's, with the Creative Units Scenario charged for them.
static object ScenarioSummary(ScenarioVoiceOptions cloud, VoiceMode mode, IReadOnlyList<ScenarioUsage.Call> calls)
{
    var spoken = calls.Where(c => c.Ok).ToList();
    var today = calls.Where(c => DateOnly.FromDateTime(c.At.LocalDateTime) == Calendar.Today).ToList();
    var last = calls.Count > 0 ? calls[^1] : null;
    return new
    {
        inUse = mode == VoiceMode.Scenario,
        keySet = cloud.HasKey,
        cloud.Name,
        cloud.Model,
        calls = calls.Count,
        letters = spoken.Count(c => !c.Test),
        tests = spoken.Count(c => c.Test),
        pipers = calls.Count(c => !c.Ok), // the cloud failed and Piper spoke instead
        cu = Math.Round(calls.Sum(c => c.Cu), 2),
        averageSeconds = spoken.Count > 0 ? Math.Round(spoken.Average(c => c.Seconds), 1) : (double?)null,
        since = calls.Count > 0 ? calls[0].At : (DateTimeOffset?)null,
        last = last is null ? null : new { last.At, last.Ok, last.Problem },
        today = new { calls = today.Count, cu = Math.Round(today.Sum(c => c.Cu), 2) },
    };
}

// The day the letters page counts from, in this season's year (a season runs into January at most): the setting's
// month-day, or 1 November if it doesn't read as one.
static DateOnly CountFrom(string? monthDay)
{
    var today = Calendar.Today;
    var year = today.Month >= 7 ? today.Year : today.Year - 1;
    return DateOnly.TryParseExact($"{year}-{monthDay?.Trim()}", "yyyy-MM-dd", out var day) && day.Month >= 7
        ? day
        : new DateOnly(year, 11, 1);
}

// now: the Pi's clock, so a page can time the hub's connection and spot an old state whatever the phone's clock says.
// idleMinutes: the train's standby as saved here; the state says what the signal box is using.
static object TrainStatus(MailTrainClient train, MqttLink mqtt, StandbySettings standby, SleepMode sleep) =>
    new
    {
        mqttConnected = mqtt.IsConnected, online = train.TrainLooksOnline, state = train.State, now = DateTimeOffset.Now,
        idleMinutes = standby.TrainIdleMinutes, runSpeed = standby.RunSpeed, resetSpeed = standby.ResetSpeed,
        sleep = new { asleep = sleep.Asleep, until = sleep.WakesAt, allDay = sleep.AllDay, keepTrain = sleep.KeepTrain },
        listen = standby.Listen,
        lowPower = new { minutes = standby.LowPowerMinutes, headlights = standby.LowPowerHeadlights, statusLight = standby.LowPowerStatusLight },
    };

// Connect and Disconnect are the "Listen for the train" switch: saved in HQ, so it holds through restarts and the night,
// and handed to the signal box with the train's other settings, which connects or lets the hub go to match.
static async Task<IResult> SetListening(bool on, StandbySettings settings)
{
    await settings.SetListenAsync(on);
    return Results.Ok();
}

static string SleepingTrain(SleepMode sleep) =>
    (sleep.AllDay ? "Sleep mode is on all day: the train rests until it's switched off. "
        : $"Sleep mode is on until {sleep.To}: the train rests till then. ") +
    "Turn it off under Power and night in the workshop to wake it now.";

// The driver sends Drive with ?speed=-100..100 (below 0 in reverse); the signal box caps it at its MaxSpeed.
static async Task<IResult> SendTrainCommand(TrainCommandKind command, int? speed, MailTrainClient train, bool force = false) =>
    command == TrainCommandKind.Drive && speed is not (>= -100 and <= 100)
        ? Results.BadRequest("Drive needs a speed from -100 to 100")
        : await train.SendCommandAsync(command, command == TrainCommandKind.Drive ? speed : null, force)
            ? Results.Ok()
            : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

// A file that's already gone, or still open somewhere, is no reason to fail: a leftover does no harm.
static void DeleteQuietly(string? path)
{
    if (path is null) return;
    try { File.Delete(path); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
}

record LoginRequest(string? Pin);
record AnswerRequest(string? Answer);
record PasswordRequest(string? Password);
record DraftRequest(string? Note);
record HoldRequest(bool Held);
record BoughtRequest(bool Bought);
record VoiceTestRequest(string? Text);
record HomeRequest(string? Town);
