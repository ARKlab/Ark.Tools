// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Ark.Tools.MediatorFramework.AzureFunctions;

/// <summary>Fails the startup of an ordered Functions host whose effective settings break the order.</summary>
/// <remarks>
/// The generator checks <c>host.json</c>. The environment of the Functions host, which the worker shares, can override
/// each of its settings.
/// </remarks>
internal sealed class OrderedFunctionsHostSettingsValidator : IHostedService
{
    private const string _hostSettings = "AzureFunctionsJobHost:";
    private const string _serviceBusSettings = _hostSettings + "extensions:serviceBus:";
    private static readonly TimeSpan _defaultLockRenewal = TimeSpan.FromMinutes(5);

    private readonly MessagingFunctionsManifest _manifest;
    private readonly TimeSpan _maximumDeliveryDuration;
    private readonly IConfiguration _configuration;

    internal OrderedFunctionsHostSettingsValidator(
        MessagingFunctionsManifest manifest,
        TimeSpan maximumDeliveryDuration,
        IConfiguration configuration)
    {
        _manifest = manifest;
        _maximumDeliveryDuration = maximumDeliveryDuration;
        _configuration = configuration;
    }

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _requireValue(_serviceBusSettings + "maxConcurrentCallsPerSession", "1");
        _requireValue(_serviceBusSettings + "prefetchCount", "0");
        _requireValue(_hostSettings + "concurrency:dynamicConcurrencyEnabled", "false");
        _requireValue("FUNCTIONS_WORKER_PROCESS_COUNT", "1");
        _requireValue("FUNCTIONS_WORKER_DYNAMIC_CONCURRENCY_ENABLED", "false");

        // A suspect can wait for as long as the longest delivery before it runs.
        _requireDuration(
            "maxAutoLockRenewalDuration",
            _readDuration(_serviceBusSettings + "maxAutoLockRenewalDuration") ?? _manifest.MaximumAutoLockRenewalDuration ?? _defaultLockRenewal);
        _requireDuration("functionTimeout", _readDuration(_hostSettings + "functionTimeout") ?? _manifest.FunctionTimeout);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private void _requireValue(string key, string required)
    {
        var value = _configuration[key];
        if (value is not null && !string.Equals(value, required, StringComparison.OrdinalIgnoreCase))
        {
            throw _invalid(FormattableString.Invariant($"Set '{key}' to '{required}', or remove it; it is '{value}'."));
        }
    }

    private TimeSpan? _readDuration(string key)
    {
        var value = _configuration[key];
        if (value is null)
            return null;

        return TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var duration)
            ? duration
            : throw _invalid(FormattableString.Invariant($"'{key}' is not a time: '{value}'."));
    }

    private void _requireDuration(string setting, TimeSpan? value)
    {
        var required = 2 * _maximumDeliveryDuration;
        if (value is null || (value >= TimeSpan.Zero && value < required))
        {
            throw _invalid(FormattableString.Invariant(
                $"Set '{setting}' in host.json to at least {required}, which is two times the longest delivery, or lower MaximumHandlerDuration of the retry policy; it is {value?.ToString() ?? "not set"}."));
        }
    }

    private InvalidOperationException _invalid(string message)
    {
        return new InvalidOperationException(FormattableString.Invariant(
            $"Participant '{_manifest.Descriptor!.Identity}' asks for ordered delivery, which these Azure Functions host settings break. {message}"));
    }
}
