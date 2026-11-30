// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using Ark.Tools.AspNetCore.Startup;
using Ark.Tools.Auth;

using AwesomeAssertions;

using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

using System.IdentityModel.Tokens.Jwt;

namespace Ark.Tools.AspNetCore.Tests;

[TestClass]
public class JwtBearerArkDefaultTests
{
    private const string _scheme = "Test";
    private const string _audience = "audience";
    private const string _issuer = "https://domain/";
    private static readonly SymmetricSecurityKey _key = new(Encoding.ASCII.GetBytes("test-only-signing-key-of-at-least-32-bytes"));

    [TestMethod]
    public async Task DefaultTokenHandler_WithArkEmailClaim_NameIsEmail()
    {
        var options = await _optionsAsync();
        var token = _token(new Dictionary<string, object>(StringComparer.Ordinal) { ["sub"] = "waad|opaque-id", [AuthClaims.ArkEmailClaim] = "user@example.com" });

        var result = await options.TokenHandlers.Single().ValidateTokenAsync(token, options.TokenValidationParameters);

        result.IsValid.Should().BeTrue();
        result.ClaimsIdentity.Name.Should().Be("user@example.com");
    }

    [TestMethod]
    public async Task DefaultTokenHandler_WithoutEmailClaim_NameIsSubject()
    {
        var options = await _optionsAsync();
        var token = _token(new Dictionary<string, object>(StringComparer.Ordinal) { ["sub"] = "waad|opaque-id" });

        var result = await options.TokenHandlers.Single().ValidateTokenAsync(token, options.TokenValidationParameters);

        result.IsValid.Should().BeTrue();
        result.ClaimsIdentity.Name.Should().Be("waad|opaque-id");
    }

    [TestMethod]
    public async Task DefaultTokenHandler_ApplicationToken_NameIsAppId()
    {
        var options = await _optionsAsync();
        var token = _token(new Dictionary<string, object>(StringComparer.Ordinal) { ["sub"] = "service-principal", ["appid"] = "app-id", ["appidacr"] = "1" });

        var result = await options.TokenHandlers.Single().ValidateTokenAsync(token, options.TokenValidationParameters);

        result.IsValid.Should().BeTrue();
        result.ClaimsIdentity.Name.Should().Be("app-id");
    }

    [TestMethod]
    public async Task LegacySecurityTokenValidator_WithArkEmailClaim_NameIsEmail()
    {
        var options = await _optionsAsync();
        var token = _token(new Dictionary<string, object>(StringComparer.Ordinal) { ["sub"] = "waad|opaque-id", [AuthClaims.ArkEmailClaim] = "user@example.com" });

        var result = await new JwtSecurityTokenHandler().ValidateTokenAsync(token, options.TokenValidationParameters);

        result.IsValid.Should().BeTrue();
        result.ClaimsIdentity.Name.Should().Be("user@example.com");
    }

    private static async Task<JwtBearerOptions> _optionsAsync()
    {
        var services = new ServiceCollection();
        services.AddAuthentication().AddJwtBearerArkDefault(_scheme, _audience, "domain", static o =>
        {
            o.TokenValidationParameters.ValidIssuer = _issuer;
            o.TokenValidationParameters.ValidAudience = _audience;
            o.TokenValidationParameters.IssuerSigningKey = _key;
        });

        var provider = services.BuildServiceProvider();
        await using (provider.ConfigureAwait(false))
        {
            return provider.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(_scheme);
        }
    }

    private static string _token(Dictionary<string, object> claims)
    {
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = _issuer,
            Audience = _audience,
            Claims = claims,
            SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.HmacSha256),
        });
    }
}
