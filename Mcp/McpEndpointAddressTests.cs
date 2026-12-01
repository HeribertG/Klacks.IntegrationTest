// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Klacks.Api.Application.Configuration;
using Klacks.Api.Domain.Constants;
using Klacks.Api.Domain.Models.Authentification;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.AspNetCore.Authentication;
using NUnit.Framework;
using Shouldly;

namespace Klacks.IntegrationTest.Mcp;

/// <summary>
/// Proves GET api/backend/personal-access-tokens/mcp-endpoint against the real request pipeline: only an Admin
/// (the one role holding CanManageAccessTokens since 2026-11-22) gets the address, a Supervisor and a planner get
/// 403, an anonymous caller 401. The address equals the resource the OAuth protected-resource metadata announces, so
/// the settings card and the tool's discovery never disagree.
/// </summary>
[TestFixture]
[NonParallelizable]
public class McpEndpointAddressTests
{
    private const string TestUserPrefix = "INTEGRATION_TEST_mcpendpoint_";
    private const string Route = "/api/backend/personal-access-tokens/mcp-endpoint";
    private const string UrlProperty = "url";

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

        await DeleteTestUsersAsync();
        _admin = await CreateUserAsync("admin", Roles.Admin);
        _supervisor = await CreateUserAsync("supervisor", Roles.Authorised);
        _planner = await CreateUserAsync("planner", null);
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        await DeleteTestUsersAsync();
        _client?.Dispose();
        _factory?.Dispose();
    }

    [Test]
    public async Task Admin_GetsTheAddressTheProtectedResourceMetadataAnnounces()
    {
        using var response = await GetAsync(MintJwt(_admin, Roles.Admin));
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        var url = document.RootElement.GetProperty(UrlProperty).GetString();

        var options = _factory.Services.GetRequiredService<IOptions<McpPublicEndpointOptions>>().Value;
        url.ShouldBe(options.PublicBaseUrl.TrimEnd('/') + "/mcp");
        url.ShouldNotContain("//mcp");

        var metadata = _factory.Services.GetRequiredService<IOptionsMonitor<McpAuthenticationOptions>>()
            .Get(McpAuthenticationDefaults.AuthenticationScheme).ResourceMetadata;
        metadata.ShouldNotBeNull();
        url.ShouldBe(metadata!.Resource?.ToString());
    }

    [Test]
    public async Task Supervisor_IsForbidden()
    {
        using var response = await GetAsync(MintJwt(_supervisor, Roles.Authorised));

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Test]
    public async Task Planner_IsForbidden()
    {
        using var response = await GetAsync(MintJwt(_planner, null));

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Test]
    public async Task Anonymous_IsUnauthorized()
    {
        using var response = await GetAsync(null);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    private async Task<HttpResponseMessage> GetAsync(string? bearerToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Route);
        if (bearerToken != null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        return await _client.SendAsync(request);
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

    private async Task DeleteTestUsersAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();

        var users = await userManager.Users
            .Where(user => user.UserName!.StartsWith(TestUserPrefix))
            .ToListAsync();

        foreach (var user in users)
        {
            await userManager.DeleteAsync(user);
        }
    }
}
