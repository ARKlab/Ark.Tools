// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Ark.Tools.Compliance;
using Ark.Tools.MediatorFramework.AzureFunctions.Boundary.OrderedFunctions;
using Ark.Tools.MediatorFramework.AzureFunctions.Generated;
using Ark.Tools.Solid;

using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Ark.Tools.MediatorFramework.AzureFunctions.Boundary.OrderedTestHost;

/// <summary>Azure Functions host of an ordered participant. Its handler writes each start and end to a file.</summary>
public static class Program
{
    /// <summary>Boots the test host.</summary>
    /// <param name="args">Process arguments.</param>
    public static void Main(string[] args)
    {
        var builder = FunctionsApplication.CreateBuilder(args);
        builder.Services.AddArkRedaction();
        builder.Services.Configure<JsonSerializerOptions>(
            static options => options.TypeInfoResolver = new DefaultJsonTypeInfoResolver());
        builder.Services.AddSingleton<ICommandHandler<OrderedWork>>(new OrderedWorkHandler(
            builder.Configuration["OrderedMessagingLog"]
                ?? throw new InvalidOperationException("OrderedMessagingLog is not set.")));
        builder.Services.AddSingleton<ICommandProcessor, SingleHandlerProcessor>();
        builder.Services.AddSingleton<IRequestProcessor, NoRequestProcessor>();
        builder.Services.ConfigureArkMessagingFunctions(
            builder.Configuration,
            ArkGeneratedMessagingFunctions.Manifest,
            static messaging => messaging.UseAzureServiceBus().UseInMemoryDataBus());
        builder.Build().Run();
    }

    private sealed class OrderedWorkHandler(string log) : ICommandHandler<OrderedWork>
    {
        private readonly Lock _lock = new();
        private readonly HashSet<OrderedWork> _failed = [];

        public async Task ExecuteAsync(OrderedWork command, CancellationToken ctk = default)
        {
            _write("start", command);
            switch (command.Action)
            {
                case WorkAction.FailOnce when _failed.Add(command):
                    throw new InvalidOperationException("The first attempt fails.");
                case WorkAction.OutlastLock:
                    await Task.Delay(TimeSpan.FromSeconds(15), ctk).ConfigureAwait(false);
                    break;
                case WorkAction.StopProcess:
                    await Task.Delay(TimeSpan.FromSeconds(1), ctk).ConfigureAwait(false);
                    Process.GetCurrentProcess().Kill();
                    break;
                default:
                    await Task.Delay(TimeSpan.FromMilliseconds(20), ctk).ConfigureAwait(false);
                    break;
            }

            _write("end", command);
        }

        private void _write(string step, OrderedWork command)
        {
            lock (_lock)
                File.AppendAllText(log, FormattableString.Invariant($"{step} {command.Key} {command.Number}\n"));
        }
    }

    private sealed class SingleHandlerProcessor(ICommandHandler<OrderedWork> handler) : ICommandProcessor
    {
        public void Execute(ICommand command)
        {
            throw new NotSupportedException();
        }

        public async Task ExecuteAsync(ICommand command, CancellationToken ctk = default)
        {
            await handler.ExecuteAsync((OrderedWork)command, ctk).ConfigureAwait(false);
        }

        public async Task ExecuteAsync<TCommand>(ICommand<TCommand> command, CancellationToken ctk = default)
            where TCommand : class, ICommand<TCommand>
        {
            await handler.ExecuteAsync((OrderedWork)(object)command, ctk).ConfigureAwait(false);
        }
    }

    private sealed class NoRequestProcessor : IRequestProcessor
    {
        public TResponse Execute<TResponse>(IRequest<TResponse> request)
        {
            throw new NotSupportedException();
        }

        public async Task<TResponse> ExecuteAsync<TResponse>(IRequest<TResponse> request, CancellationToken ctk = default)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            throw new NotSupportedException();
        }

        public async Task<TResponse> ExecuteAsync<TRequest, TResponse>(IRequest<TRequest, TResponse> request, CancellationToken ctk = default)
            where TRequest : class, IRequest<TRequest, TResponse>
        {
            await Task.CompletedTask.ConfigureAwait(false);
            throw new NotSupportedException();
        }
    }
}
