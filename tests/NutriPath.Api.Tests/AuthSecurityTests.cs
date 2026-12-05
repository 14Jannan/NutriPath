using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NutriPath.Api.Data;
using NutriPath.Api.DTOs;
using NutriPath.Api.Models;
using NutriPath.Api.Services;

namespace NutriPath.Api.Tests;

public class AuthSecurityTests
{
    private const string Password = "test-only-password";

    private sealed class CapturingEmail : IEmailService
    {
        public List<string> Bodies { get; } = new();
        public Task SendAsync(string to, string subject, string body)
        {
            Bodies.Add(body);
            return Task.CompletedTask;
        }
        public string LastCode => Regex.Match(Bodies[^1], @"\b\d{6}\b").Value;
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed record Harness(NutriPathDbContext Db, AuthService Auth, CapturingEmail Email, Clock Clock) : IDisposable
    {
        public void Dispose() => Db.Dispose();
    }

    private static Harness Create()
    {
        var db = TestDb.Create();
        var jwt = Options.Create(new JwtSettings
        {
            Key = "test-only-signing-key-that-is-long-enough-for-hmac-sha256", Issuer = "i", Audience = "a",
            AccessTokenMinutes = 15, RefreshTokenDays = 7,
        });
        var email = new CapturingEmail();
        var clock = new Clock();
        var auth = new AuthService(db, new PasswordHasher(), new JwtTokenService(jwt), email, NullLogger<AuthService>.Instance, jwt,
            new OtpService(db, jwt, clock));
        return new Harness(db, auth, email, clock);
    }

    private static async Task<User> RegisterAsync(Harness h, string email = "student@uni.lk")
    {
        await h.Auth.RegisterAsync(new RegisterRequest("Student", email, Password));
        return await h.Db.Users.SingleAsync(u => u.Email == email);
    }

    private static async Task<AuthResponse> LoginAsync(Harness h, User user, string device = "Pixel")
    {
        if (!user.EmailVerified)
        {
            user.EmailVerified = true;
            await h.Db.SaveChangesAsync();
        }
        return await h.Auth.LoginAsync(new LoginRequest(user.Email, Password), new ClientInfo(device, "test", false));
    }

    [Fact]
    public async Task CodesAreStoredOnlyAsHashes()
    {
        using var h = Create();
        var user = await RegisterAsync(h);
        var code = h.Email.LastCode;
        var challenge = await h.Db.OtpChallenges.SingleAsync();
        Assert.DoesNotContain(code, challenge.CodeHash);
        Assert.Null(user.EmailVerificationCode); // the old plaintext column is no longer written

        await h.Auth.VerifyOtpAsync(new VerifyOtpRequest(user.Email, code));
        Assert.True((await h.Db.Users.SingleAsync()).EmailVerified);
    }

    [Fact]
    public async Task ACodeWorksOnlyOnce()
    {
        using var h = Create();
        var user = await RegisterAsync(h);
        await h.Auth.ForgotPasswordAsync(new ForgotPasswordRequest(user.Email));
        var code = h.Email.LastCode;
        await h.Auth.ResetPasswordAsync(new ResetPasswordRequest(user.Email, code, "a-brand-new-password"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.Auth.ResetPasswordAsync(new ResetPasswordRequest(user.Email, code, "another-new-password")));
    }

    [Fact]
    public async Task TwoParallelResetsWithOneCodeCantBothSucceed()
    {
        var name = Guid.NewGuid().ToString();
        var options = new DbContextOptionsBuilder<NutriPathDbContext>().UseInMemoryDatabase(name).Options;
        var jwt = Options.Create(new JwtSettings { Key = "test-only-signing-key-that-is-long-enough-for-hmac-sha256", RefreshTokenDays = 7 });
        var email = new CapturingEmail();
        AuthService NewAuth(NutriPathDbContext db) => new(db, new PasswordHasher(), new JwtTokenService(jwt), email,
            NullLogger<AuthService>.Instance, jwt, new OtpService(db, jwt, TimeProvider.System));

        using (var db = new NutriPathDbContext(options))
        {
            var user = TestDb.AddUser(db);
            await NewAuth(db).ForgotPasswordAsync(new ForgotPasswordRequest(user.Email));
        }
        string userEmail;
        using (var db = new NutriPathDbContext(options)) userEmail = db.Users.Single().Email;
        var code = email.LastCode;

        // Both requests load the open challenge before either saves.
        using var db1 = new NutriPathDbContext(options);
        using var db2 = new NutriPathDbContext(options);
        var c1 = await db1.OtpChallenges.SingleAsync();
        var c2 = await db2.OtpChallenges.SingleAsync();
        var results = await Task.WhenAll(
            Attempt(() => NewAuth(db1).ResetPasswordAsync(new ResetPasswordRequest(userEmail, code, "first-new-password"))),
            Attempt(() => NewAuth(db2).ResetPasswordAsync(new ResetPasswordRequest(userEmail, code, "second-new-password"))));
        Assert.Single(results, ok => ok);

        static async Task<bool> Attempt(Func<Task> action)
        {
            try { await action(); return true; }
            catch (Exception ex) when (ex is InvalidOperationException or DbUpdateConcurrencyException) { return false; }
        }
    }

    [Fact]
    public async Task FiveWrongGuessesLockTheCode()
    {
        using var h = Create();
        var user = await RegisterAsync(h);
        var code = h.Email.LastCode;
        var wrong = code == "111111" ? "222222" : "111111";
        for (var i = 0; i < OtpService.MaxFailedAttempts - 1; i++)
            await Assert.ThrowsAsync<InvalidOperationException>(() => h.Auth.VerifyOtpAsync(new VerifyOtpRequest(user.Email, wrong)));
        var locked = await Assert.ThrowsAsync<InvalidOperationException>(() => h.Auth.VerifyOtpAsync(new VerifyOtpRequest(user.Email, wrong)));
        Assert.Contains("Too many", locked.Message);

        // Even the right code no longer works; a new one must be requested.
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Auth.VerifyOtpAsync(new VerifyOtpRequest(user.Email, code)));
        Assert.False((await h.Db.Users.SingleAsync()).EmailVerified);
    }

    [Fact]
    public async Task ExpiredCodesAreRejected()
    {
        using var h = Create();
        var user = await RegisterAsync(h);
        var code = h.Email.LastCode;
        h.Clock.Now += OtpService.Lifetime + TimeSpan.FromSeconds(1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Auth.VerifyOtpAsync(new VerifyOtpRequest(user.Email, code)));
    }

    [Fact]
    public async Task ResendingIsLimitedByACooldownAndReplacesTheOldCode()
    {
        using var h = Create();
        var user = await RegisterAsync(h);
        var first = h.Email.LastCode;

        await h.Auth.ResendVerificationAsync(user.Email); // within the cooldown: silently ignored
        Assert.Single(h.Email.Bodies);

        h.Clock.Now += OtpService.ResendCooldown;
        await h.Auth.ResendVerificationAsync(user.Email);
        Assert.Equal(2, h.Email.Bodies.Count);
        var second = h.Email.LastCode;

        if (first != second)
            await Assert.ThrowsAsync<InvalidOperationException>(() => h.Auth.VerifyOtpAsync(new VerifyOtpRequest(user.Email, first)));
        await h.Auth.VerifyOtpAsync(new VerifyOtpRequest(user.Email, second));
    }

    [Fact]
    public async Task UnknownEmailsGetTheSameSilentResult()
    {
        using var h = Create();
        await h.Auth.ForgotPasswordAsync(new ForgotPasswordRequest("nobody@uni.lk"));
        await h.Auth.ResendVerificationAsync("nobody@uni.lk");
        Assert.Empty(h.Email.Bodies);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => h.Auth.VerifyOtpAsync(new VerifyOtpRequest("nobody@uni.lk", "123456")));
        Assert.Equal("Invalid or expired code.", ex.Message);
    }

    [Fact]
    public async Task EachDeviceGetsItsOwnSession()
    {
        using var h = Create();
        var user = await RegisterAsync(h);
        var phone = await LoginAsync(h, user, "Phone");
        var laptop = await LoginAsync(h, user, "Laptop");
        Assert.NotEqual(phone.SessionId, laptop.SessionId);

        var sessions = await h.Auth.ListSessionsAsync(user.Id, phone.SessionId);
        Assert.Equal(2, sessions.Count);
        Assert.True(sessions.Single(s => s.DeviceName == "Phone").IsCurrent);

        // Signing the laptop out leaves the phone working.
        Assert.True(await h.Auth.RevokeSessionAsync(user.Id, laptop.SessionId!.Value));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => h.Auth.RefreshAsync(new RefreshRequest(laptop.RefreshToken)));
        await h.Auth.RefreshAsync(new RefreshRequest(phone.RefreshToken));
    }

    [Fact]
    public async Task UsersCantRevokeSomeoneElsesSession()
    {
        using var h = Create();
        var a = await RegisterAsync(h, "a@uni.lk");
        var b = await RegisterAsync(h, "b@uni.lk");
        var bSession = await LoginAsync(h, b);
        Assert.False(await h.Auth.RevokeSessionAsync(a.Id, bSession.SessionId!.Value));
        await h.Auth.RefreshAsync(new RefreshRequest(bSession.RefreshToken));
    }

    [Fact]
    public async Task ReplayingAnOldRefreshTokenEndsTheWholeSession()
    {
        using var h = Create();
        var user = await RegisterAsync(h);
        var login = await LoginAsync(h, user);
        var next = await h.Auth.RefreshAsync(new RefreshRequest(login.RefreshToken));

        // The first token was exchanged a while ago, then shows up again: someone copied it.
        var spent = await h.Db.RefreshTokens.SingleAsync(t => t.UsedAtUtc != null);
        spent.UsedAtUtc = DateTime.UtcNow - AuthService.ReuseGrace - TimeSpan.FromSeconds(5);
        await h.Db.SaveChangesAsync();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => h.Auth.RefreshAsync(new RefreshRequest(login.RefreshToken)));
        Assert.Equal("replay", (await h.Db.UserSessions.SingleAsync()).RevokedReason);
        // The legitimate holder's newer token is ended too.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => h.Auth.RefreshAsync(new RefreshRequest(next.RefreshToken)));
    }

    [Fact]
    public async Task AnImmediateDuplicateRefreshIsRefusedWithoutEndingTheSession()
    {
        using var h = Create();
        var user = await RegisterAsync(h);
        var login = await LoginAsync(h, user);
        var next = await h.Auth.RefreshAsync(new RefreshRequest(login.RefreshToken));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => h.Auth.RefreshAsync(new RefreshRequest(login.RefreshToken)));
        Assert.Null((await h.Db.UserSessions.SingleAsync()).RevokedAtUtc);
        await h.Auth.RefreshAsync(new RefreshRequest(next.RefreshToken));
    }

    [Fact]
    public async Task APasswordResetSignsOutEveryDevice()
    {
        using var h = Create();
        var user = await RegisterAsync(h);
        var phone = await LoginAsync(h, user, "Phone");
        var laptop = await LoginAsync(h, user, "Laptop");
        var stampBefore = user.SecurityStamp;

        await h.Auth.ForgotPasswordAsync(new ForgotPasswordRequest(user.Email));
        await h.Auth.ResetPasswordAsync(new ResetPasswordRequest(user.Email, h.Email.LastCode, "a-brand-new-password"));

        Assert.NotEqual(stampBefore, (await h.Db.Users.SingleAsync()).SecurityStamp);
        Assert.All(await h.Db.UserSessions.ToListAsync(), s => Assert.Equal("password-reset", s.RevokedReason));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => h.Auth.RefreshAsync(new RefreshRequest(phone.RefreshToken)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => h.Auth.RefreshAsync(new RefreshRequest(laptop.RefreshToken)));
    }

    [Fact]
    public async Task AStampChangeFromElsewhereEndsOlderSessions()
    {
        using var h = Create();
        var user = await RegisterAsync(h);
        var login = await LoginAsync(h, user);
        user.SecurityStamp = Guid.NewGuid().ToString("N"); // e.g. an administrator revoked sessions
        await h.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => h.Auth.RefreshAsync(new RefreshRequest(login.RefreshToken)));
        Assert.Empty(await h.Auth.ListSessionsAsync(user.Id, null));
    }

    [Fact]
    public async Task APreUpgradeRefreshTokenBecomesADeviceSession()
    {
        using var h = Create();
        var user = await RegisterAsync(h);
        user.EmailVerified = true;
        user.RefreshTokenHash = new JwtTokenService(Options.Create(new JwtSettings())).HashRefreshToken("legacy-token");
        user.RefreshTokenExpiresAtUtc = DateTime.UtcNow.AddDays(1);
        await h.Db.SaveChangesAsync();

        var response = await h.Auth.RefreshAsync(new RefreshRequest("legacy-token"), new ClientInfo("Old phone", null, false));
        Assert.NotNull(response.SessionId);
        Assert.Null((await h.Db.Users.SingleAsync()).RefreshTokenHash);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => h.Auth.RefreshAsync(new RefreshRequest("legacy-token")));
        await h.Auth.RefreshAsync(new RefreshRequest(response.RefreshToken));
    }

    [Fact]
    public async Task RevokingADeviceRejectsItsAccessTokenEndToEnd()
    {
        await using var factory = new NutriPathApiFactory();
        string email;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NutriPathDbContext>();
            var seeded = TestDb.AddUser(db);
            seeded.PasswordHash = scope.ServiceProvider.GetRequiredService<IPasswordHasher>().Hash(Password);
            db.SaveChanges();
            email = seeded.Email;
        }
        using var client = factory.CreateClient();
        async Task<AuthResponse> Login(string device)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login") { Content = JsonContent.Create(new { email, password = Password }) };
            request.Headers.Add("X-Device-Name", device);
            var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
        }
        var phone = await Login("Phone");
        var tablet = await Login("Tablet");

        using var phoneClient = factory.CreateClient();
        phoneClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", phone.AccessToken);
        var list = await phoneClient.GetFromJsonAsync<List<SessionInfo>>("/api/account/sessions");
        Assert.Equal(2, list!.Count);

        Assert.Equal(HttpStatusCode.OK, (await phoneClient.PostAsync("/api/account/sessions/revoke-others", null)).StatusCode);
        using var tabletClient = factory.CreateClient();
        tabletClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tablet.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await tabletClient.GetAsync("/api/profile/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await phoneClient.GetAsync("/api/profile/me")).StatusCode);
    }
}
