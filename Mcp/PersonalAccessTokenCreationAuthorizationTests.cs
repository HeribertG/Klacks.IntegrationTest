// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Klacks.Api.Domain.Constants;
using Klacks.Api.Domain.Models.Authentification;
using Klacks.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;
using Shouldly;

namespace Klacks.IntegrationTest.Mcp;

/// <summary>
/// Proves POST api/backend/personal-access-tokens against the real request pipeline and Npgsql: only an Admin
/// (the one role holding CanManageAccessTokens since 2026-11-22) can mint a personal access token. A Supervisor
/// and a planner get 403 and no row is written for them; an Admin gets the token once, in plain text. Rows the
/// test creates are removed by their id, and the test users by their INTEGRATION_TEST_ prefix.
/// </summary>
[TestFixture]
[NonParallelizable]
public class PersonalAccessTokenCreationAuthorizationTests
{
    private const string TestUserPrefix = "INTEGRATION_TEST_patcreate_";
    private const string Route = "/api/backend/personal-access-tokens";
    private const string TokenProperty = "token";
    private const string IdProperty = "id";
    private const string TokenName = "INTEGRATION_TEST_patcreate_token";
    private const int ExpiresInDays = 1;

    private readonly List<Guid> _createdTokenIds = [];
    private McpCapTestWebApplicationFactory _factory = null!;
    private HttpClient _client = null!;
    private AppUser _admin = null!;
    private AppUser _supervisor = null!;
    private AppUser _planner = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _factory = new McpCapTestWebApplicationFactory();
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        await DeleteTestDataAsync();
        _admin = await CreateUserAsync("admin", Roles.Admin);
        _supervisor = await CreateUserAsync("supervisor", Roles.Authorised);
        _planner = await CreateUserAsync("planner", null);
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        await DeleteTestDataAsync();
        _client?.Dispose();
        _factory?.Dispose();
    }

    [Test]
    public async Task Supervisor_IsForbiddenAndNoTokenRowIsWritten()
    {
        using var response = await PostAsync(MintJwt(_supervisor, Roles.Authorised));

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await CountTokensAsync(_supervisor)).ShouldBe(0);
    }

    [Test]
    public async Task Planner_IsForbiddenAndNoTokenRowIsWritten()
    {
        using var response = await PostAsync(MintJwt(_planner, null));

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await CountTokensAsync(_planner)).ShouldBe(0);
    }

    [Test]
    public async Task Anonymous_IsUnauthorized()
    {
        using var response = await PostAsync(null);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task Admin_CreatesTheTokenAndGetsItsValueOnce()
    {
        using var response = await PostAsync(MintJwt(_admin, Roles.Admin));
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        var createdId = document.RootElement.GetProperty(IdProperty).GetGuid();
        _createdTokenIds.Add(createdId);

        document.RootElement.GetProperty(TokenProperty).GetString().ShouldNotBeNullOrWhiteSpace();
        (await CountTokensAsync(_admin)).ShouldBe(1);
    }

    private async Task<HttpResponseMessage> PostAsync(string? bearerToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Route)
        {
            Content = JsonContent.Create(new { name = TokenName, expiresInDays = ExpiresInDays })
        };
        if (bearerToken != null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        return await _client.SendAsync(request);
    }

    private async Task<int> CountTokensAsync(AppUser owner)
    {
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<DataBaseContext>();

        return await context.Set<PersonalAccessToken>()
            .IgnoreQueryFilters()
            .CountAsync(token => token.UserId == owner.Id);
    }

    private string MintJwt(AppUser user, string? role)
    {
        var settings = _factory.Services.GetRequiredService<JwtSettings>();
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(settings.Secret));
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Name, user.UserName!),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
        };
        if (role != null)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        var token = new JwtSecurityToken(
            issuer: settings.ValidIssuer,
            audience: settings.ValidAudience,
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private async Task<AppUser> CreateUserAsync(string suffix, string? role)
    {
        using var scope = _factory.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();

        var user = new AppUser
        {
            UserName = TestUserPrefix + suffix,
            Email = TestUserPrefix + suffix + "@example.invalid",
            FirstName = TestUserPrefix + suffix,
            LastName = TestUserPrefix + suffix
        };

        var created = await userManager.CreateAsync(user);
        created.Succeeded.ShouldBeTrue(string.Join("; ", created.Errors.Select(error => error.Description)));

        if (role != null)
        {
            var roleAdded = await userManager.AddToRoleAsync(user, role);
            roleAdded.Succeeded.ShouldBeTrue(string.Join("; ", roleAdded.Errors.Select(error => error.Description)));
        }

        return user;
    }

    private async Task DeleteTestDataAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<DataBaseContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();

        var users = await userManager.Users
            .Where(user => user.UserName!.StartsWith(TestUserPrefix))
            .ToListAsync();

        foreach (var user in users)
        {
            await context.Set<PersonalAccessToken>()
                .IgnoreQueryFilters()
                .Where(token => token.UserId == user.Id)
                .ExecuteDeleteAsync();

            await userManager.DeleteAsync(user);
        }

        var createdIds = _createdTokenIds.ToList();
        await context.Set<PersonalAccessToken>()
            .IgnoreQueryFilters()
            .Where(token => createdIds.Contains(token.Id))
            .ExecuteDeleteAsync();
    }
}
