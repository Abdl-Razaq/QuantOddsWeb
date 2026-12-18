using System.Collections.Concurrent;
using System.Security.Authentication;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using MathNet.Numerics.Distributions;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Memory;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddMemoryCache();

// 1. RATE LIMITING: Protects your server & API quota from bots/spam
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddFixedWindowLimiter("api_limit", opt =>
    {
        opt.PermitLimit = 25; // Max 25 calculations per minute per visitor IP
        opt.Window = TimeSpan.FromMinutes(1);
        opt.QueueLimit = 0;
    });
});

var app = builder.Build();

// 2. SECURITY HEADERS: Protects visitors against clickjacking & MIME sniffing
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRateLimiter();

// 3. SECRETS FROM ENVIRONMENT VARIABLES (Never hardcoded in GitHub!)
string apiKey = Environment.GetEnvironmentVariable("FOOTBALL_API_KEY") ?? "";
string adminStatsKey = Environment.GetEnvironmentVariable("ADMIN_STATS_KEY") ?? "change-me-in-render";

var dailyPredictions = new ConcurrentDictionary<string, int>();

var handler = new HttpClientHandler
{
    ServerCertificateCustomValidationCallback = (sender, cert, chain, sslPolicyErrors) => true,
    SslProtocols = SslProtocols.Tls12
};
var httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };

var validLeagues = new HashSet<string> { "PL", "PD", "SA", "BL1", "FL1", "CL", "ELC", "DED", "PPL", "BSA" };

// ============================================================================
// ENDPOINT 1: LOAD LEAGUE TEAMS (Cached 4 Hours + Rate Limited)
// ============================================================================
app.MapGet("/api/league/{code}", async (string code, IMemoryCache cache) =>
{
    if (string.IsNullOrWhiteSpace(code) || code.Length > 5)
        return Results.BadRequest(new { error = "Invalid league code." });

    code = code.Trim().ToUpper();
    if (!validLeagues.Contains(code))
        return Results.BadRequest(new { error = "Unsupported league code." });

    if (string.IsNullOrWhiteSpace(apiKey))
        return Results.Problem("Server API key is not configured.");

    string cacheKey = $"league_model_{code}";

    if (!cache.TryGetValue(cacheKey, out LeagueModel? model))
    {
        var matches = await FetchMatchesAsync(httpClient, code, apiKey);
        if (matches == null || matches.Count == 0)
            return Results.Problem("Unable to fetch match data right now. Try again shortly.");

        model = BuildShrunkLeagueModel(matches, decayRate: 0.005, priorWeight: 6.0);
        cache.Set(cacheKey, model, TimeSpan.FromHours(4));
    }

    return Results.Ok(new
    {
        league = code,
        matchCount = model!.MatchCount,
        teams = model.Ratings.Keys.OrderBy(t => t).ToList()
    });
}).RequireRateLimiting("api_limit");

// ============================================================================
// ENDPOINT 2: PREDICT FIXTURE & EVALUATE +EV / KELLY STAKE (Rate Limited)
// ============================================================================
app.MapPost("/api/predict", (PredictionRequest req, IMemoryCache cache) =>
{
    if (string.IsNullOrWhiteSpace(req.League) || req.League.Length > 5 ||
        string.IsNullOrWhiteSpace(req.HomeTeam) || req.HomeTeam.Length > 60 ||
        string.IsNullOrWhiteSpace(req.AwayTeam) || req.AwayTeam.Length > 60)
    {
        return Results.BadRequest(new { error = "Invalid input format." });
    }

    string code = req.League.Trim().ToUpper();
    if (!cache.TryGetValue($"league_model_{code}", out LeagueModel? model) || model == null)
        return Results.BadRequest(new { error = "Please select a league first." });

    if (!model.Ratings.ContainsKey(req.HomeTeam) || !model.Ratings.ContainsKey(req.AwayTeam))
        return Results.BadRequest(new { error = "Invalid team selection." });

    if (req.HomeTeam == req.AwayTeam)
        return Results.BadRequest(new { error = "Home and Away teams cannot be the same." });

    string todayKey = DateTime.UtcNow.ToString("yyyy-MM-dd");
    dailyPredictions.AddOrUpdate(todayKey, 1, (_, count) => count + 1);

    var home = model.Ratings[req.HomeTeam];
    var away = model.Ratings[req.AwayTeam];

    var probs = PredictMarkets(
        home.HomeAttack, away.AwayDefense,
        away.AwayAttack, home.HomeDefense,
        model.AvgHome, model.AvgAway
    );

    var markets = new List<MarketResult>
    {
        BuildMarket("1", $"{req.HomeTeam} Win", probs.homeWin),
        BuildMarket("X", "Draw", probs.draw),
        BuildMarket("2", $"{req.AwayTeam} Win", probs.awayWin),
        BuildMarket("O25", "Over 2.5 Goals", probs.over25),
        BuildMarket("U25", "Under 2.5 Goals", probs.under25),
        BuildMarket("BTTS_Y", "Both Teams To Score (Yes)", probs.bttsYes),
        BuildMarket("BTTS_N", "Both Teams To Score(No)", probs.bttsNo)
    };

    KellyResult? kelly = null;
    if (!string.IsNullOrEmpty(req.SelectedMarket) && req.BookieOdds > 1.01 && req.BookieOdds <= 1000 && req.Bankroll > 0 && req.Bankroll <= 100_000_000)
    {
        var target = markets.FirstOrDefault(m => m.Code == req.SelectedMarket);
        if (target != null)
        {
            double evPct = (target.Probability * req.BookieOdds - 1.0) * 100.0;
            double bNet = req.BookieOdds - 1.0;
            double q = 1.0 - target.Probability;
            double fullKelly = (bNet * target.Probability - q) / bNet;
            double safeStakePct = evPct >= 2.0 ? Math.Min(Math.Max(0, fullKelly * 0.25), 0.05) : 0;

            kelly = new KellyResult
            {
                MarketName = target.Name,
                FairOdds = target.FairOdds,
                BookieOdds = req.BookieOdds,
                EvPercent = Math.Round(evPct, 2),
                IsValue = evPct >= 2.0,
                StakePercent = Math.Round(safeStakePct * 100, 2),
                RecommendedStakeNgn = Math.Round(req.Bankroll * safeStakePct, 2)
            };
        }
    }

    return Results.Ok(new { markets, kelly });
}).RequireRateLimiting("api_limit");

// ============================================================================
// ENDPOINT 3: PROTECTED DAILY STATS & HEALTH PING
// ============================================================================
app.MapGet("/api/health", () => Results.Ok(new { status = "alive", utc = DateTime.UtcNow }));

app.MapGet("/api/stats", (string? key) =>
{
    if (string.IsNullOrWhiteSpace(key) || key != adminStatsKey)
        return Results.Unauthorized();

    string todayKey = DateTime.UtcNow.ToString("yyyy-MM-dd");
    dailyPredictions.TryGetValue(todayKey, out int todayCount);
    return Results.Ok(new
    {
        dateUtc = todayKey,
        predictionsToday = todayCount,
        totalPredictionsSinceBoot = dailyPredictions.Values.Sum()
    });
});

app.Run();

// ============================================================================
// CORE QUANTITATIVE ENGINE HELPERS
// ============================================================================
static async Task<List<MatchData>?> FetchMatchesAsync(HttpClient client, string code, string token)
{
    try
    {
        string url = "https://api.football-data.org/v4/competitions/" + code + "/matches";
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("X-Auth-Token", token);
        request.Headers.Add("User-Agent", "QuantOddsWeb/1.0");

        var response = await client.SendAsync(request);
        if (!response.IsSuccessStatusCode) return null;

        string json = await response.Content.ReadAsStringAsync();
        if (json.TrimStart().StartsWith("<")) return null;

        var data = JsonSerializer.Deserialize<ApiResponse>(json);
        return data?.Matches?.Where(m => m.Status == "FINISHED" && m.Score?.FullTime?.Home != null).ToList();
    }
    catch
    {
        return null;
    }
}

static LeagueModel BuildShrunkLeagueModel(List<MatchData> matches, double decayRate, double priorWeight)
{
    DateTime latestDate = matches.Max(m => m.UtcDate);
    var weighted = matches.Select(m => new
    {
        Match = m,
        Weight = Math.Exp(-decayRate * Math.Max(0, (latestDate - m.UtcDate).TotalDays))
    }).ToList();

    double totalW = weighted.Sum(x => x.Weight);
    double avgHome = weighted.Sum(x => x.Match.Score!.FullTime!.Home!.Value * x.Weight) / totalW;
    double avgAway = weighted.Sum(x => x.Match.Score!.FullTime!.Away!.Value * x.Weight) / totalW;

    var teams = matches.Select(m => m.HomeTeam!.Name!).Union(matches.Select(m => m.AwayTeam!.Name!)).Distinct();
    var ratings = new Dictionary<string, TeamRatings>();

    foreach (var team in teams)
    {
        var hGames = weighted.Where(x => x.Match.HomeTeam!.Name == team).ToList();
        var aGames = weighted.Where(x => x.Match.AwayTeam!.Name == team).ToList();

        double hW = hGames.Sum(x => x.Weight);
        double aW = aGames.Sum(x => x.Weight);

        double hScored = (hGames.Sum(x => x.Match.Score!.FullTime!.Home!.Value * x.Weight) + priorWeight * avgHome) / (hW + priorWeight);
        double hConceded = (hGames.Sum(x => x.Match.Score!.FullTime!.Away!.Value * x.Weight) + priorWeight * avgAway) / (hW + priorWeight);
        double aScored = (aGames.Sum(x => x.Match.Score!.FullTime!.Away!.Value * x.Weight) + priorWeight * avgAway) / (aW + priorWeight);
        double aConceded = (aGames.Sum(x => x.Match.Score!.FullTime!.Home!.Value * x.Weight) + priorWeight * avgHome) / (aW + priorWeight);

ratings[team] = new TeamRatings(
hScored / avgHome,
hConceded / avgAway,
aScored / avgAway,
aConceded / avgHome
);
}
return new LeagueModel(matches.Count, avgHome, avgAway, ratings);
}
static (double homeWin, double draw, double awayWin, double over25, double under25, double bttsYes, double bttsNo) PredictMarkets(
double hAtt, double aDef, double aAtt, double hDef, double avgH, double avgA)
{
double expH = Math.Max(0.01, hAtt * aDef * avgH);
double expA = Math.Max(0.01, aAtt * hDef * avgA);
int max = 10;
double[] hMat = Enumerable.Range(0, max).Select(i => Poisson.PMF(expH, i)).ToArray();
double[] aMat = Enumerable.Range(0, max).Select(j => Poisson.PMF(expA, j)).ToArray();
double hw = 0, dr = 0, aw = 0, o25 = 0, u25 = 0, by = 0, bn = 0;
for (int h = 0; h < max; h++)
{
for (int a = 0; a < max; a++)
{
double p = hMat[h] * aMat[a];
if (h > a) hw += p; else if (h == a) dr += p; else aw += p;
if (h + a > 2.5) o25 += p; else u25 += p;
if (h > 0 && a > 0) by += p; else bn += p;
}
}
return (hw, dr, aw, o25, u25, by, bn);
}
static MarketResult BuildMarket(string code, string name, double prob) =>
new(code, name, prob, Math.Round(prob * 100, 2), Math.Round(1.0 / prob, 2));
record TeamRatings(double HomeAttack, double HomeDefense, double AwayAttack, double AwayDefense);
record LeagueModel(int MatchCount, double AvgHome, double AvgAway, Dictionary<string, TeamRatings> Ratings);
record PredictionRequest(string League, string HomeTeam, string AwayTeam, string? SelectedMarket, double BookieOdds, double Bankroll);
record MarketResult(string Code, string Name, double Probability, double ProbabilityPct, double FairOdds);
record KellyResult
{
public string MarketName { get; init; } = "";
public double FairOdds { get; init; }
public double BookieOdds { get; init; }
public double EvPercent { get; init; }
public bool IsValue { get; init; }
public double StakePercent { get; init; }
public double RecommendedStakeNgn { get; init; }
}
class ApiResponse { [JsonPropertyName("matches")] public List<MatchData>? Matches { get; set; } }
class MatchData
{
[JsonPropertyName("status")] public string? Status { get; set; }
[JsonPropertyName("utcDate")] public DateTime UtcDate { get; set; }
[JsonPropertyName("homeTeam")] public TeamInfo? HomeTeam { get; set; }
[JsonPropertyName("awayTeam")] public TeamInfo? AwayTeam { get; set; }
[JsonPropertyName("score")] public ScoreInfo? Score { get; set; }
}
class TeamInfo { [JsonPropertyName("name")] public string? Name { get; set; } }
class ScoreInfo { [JsonPropertyName("fullTime")] public FullTimeScore? FullTime { get; set; } }
class FullTimeScore { [JsonPropertyName("home")] public int? Home { get; set; } [JsonPropertyName("away")] public int? Away { get; set; } }