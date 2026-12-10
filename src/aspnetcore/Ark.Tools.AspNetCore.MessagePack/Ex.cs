// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information. 
using MessagePack;

using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Ark.Tools.AspNetCore.MessagePackFormatter;

public static class Ex
{
    internal const string _messagePackDefaultRequiresDynamicCodeMessage =
        "MessagePackSerializerOptions.Default closes generic formatters at run time. For Native AOT, pass a factory chain built on MessagePackFormatterFactory.DefaultAot.";

    internal const string _messagePackDefaultRequiresUnreferencedCodeMessage =
        "MessagePackSerializerOptions.Default ends in a reflection tier. For trimmed applications, pass a factory chain built on MessagePackFormatterFactory.DefaultAot.";

    public static void AddMessagePackFormatter(this IServiceCollection services, MessagePackFormatterFactory? factory = null)
    {
        if (factory != null)
            services.TryAddSingleton(factory);
        services.TryAddEnumerable(ServiceDescriptor.Transient<IConfigureOptions<MvcOptions>, MessagePackFormatterSetup>());
    }
}
