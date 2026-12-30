// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using AwesomeAssertions;

using Ark.Tools.NLog;

using MailKit.Security;

using NLog;
using NLog.MailKit;

namespace Ark.Tools.Core.Tests;

/// <summary>Tests the default NLog target thresholds.</summary>
[TestClass]
[DoNotParallelize]
public class NLogConfigurerTests
{
    /// <summary>Verifies the database target threshold for each environment.</summary>
    [TestMethod]
    [DataRow("Production", "Warn", "Info")]
    [DataRow("Test", "Info", "Debug")]
    public void WithArkDefaultTargetsAndRules_UsesExpectedDatabaseThreshold(string environment, string expectedLevelName, string disabledLevelName)
    {
        var expectedLevel = LogLevel.FromString(expectedLevelName);
        var disabledLevel = LogLevel.FromString(disabledLevelName);
        var originalEnvironment = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT");
        var originalConfiguration = LogManager.Configuration;

        try
        {
            Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", environment);

            NLogConfigurer.For("NLogConfigurerTests")
                .WithArkDefaultTargetsAndRules(new NLogConfigurer.Config(
                    SQLConnectionString: "invalid",
                    EnableConsole: false,
                    Async: false))
                .Apply();

            var databaseRule = LogManager.Configuration!.LoggingRules
                .Single(static rule => rule.RuleName == $"{NLogConfigurer.DatabaseTarget}-*");

            databaseRule.IsLoggingEnabledForLevel(expectedLevel).Should().BeTrue();
            databaseRule.IsLoggingEnabledForLevel(disabledLevel).Should().BeFalse();
        }
        finally
        {
            Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", originalEnvironment);
            LogManager.Configuration = originalConfiguration;
        }
    }

    /// <summary>Verifies that Azure loggers are limited to warning level and above.</summary>
    [TestMethod]
    public void For_AddsAzureWarningRule()
    {
        var originalConfiguration = LogManager.Configuration;

        try
        {
            NLogConfigurer.For("NLogConfigurerTests").Apply();

            var azureRule = LogManager.Configuration!.LoggingRules
                .Single(static rule => rule.LoggerNamePattern == "Azure.*");

            azureRule.IsLoggingEnabledForLevel(LogLevel.Trace).Should().BeFalse();
            azureRule.IsLoggingEnabledForLevel(LogLevel.Info).Should().BeFalse();
            azureRule.IsLoggingEnabledForLevel(LogLevel.Warn).Should().BeTrue();
        }
        finally
        {
            LogManager.Configuration = originalConfiguration;
        }
    }

    /// <summary>
    /// Verifies the TLS mode of the mail target: implicit TLS on port 465 only, STARTTLS on the other ports.
    /// </summary>
    [TestMethod]
    [DataRow(true, 587, SecureSocketOptions.StartTls)]
    [DataRow(true, 25, SecureSocketOptions.StartTls)]
    [DataRow(true, 465, SecureSocketOptions.SslOnConnect)]
    [DataRow(false, 25, SecureSocketOptions.StartTlsWhenAvailable)]
    public void WithMailTarget_UsesTlsModeOfThePort(bool useSsl, int port, SecureSocketOptions expected)
    {
        var originalConfiguration = LogManager.Configuration;

        try
        {
            NLogConfigurer.For("NLogConfigurerTests")
                .WithMailTarget("to@example.com", "smtp.example.com", port, "user", "test", useSsl, async: false)
                .Apply();

            var target = LogManager.Configuration!.FindTargetByName<MailTarget>(NLogConfigurer.MailTarget)!;
            var logEvent = LogEventInfo.CreateNullEvent();

            // EnableSsl forces implicit TLS on any port and overrides SecureSocketOption.
            target.EnableSsl.RenderValue(logEvent).Should().BeFalse();
            target.SecureSocketOption.RenderValue(logEvent).Should().Be(expected);
        }
        finally
        {
            LogManager.Configuration = originalConfiguration;
        }
    }
}
