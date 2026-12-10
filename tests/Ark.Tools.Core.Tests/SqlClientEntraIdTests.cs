// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using AwesomeAssertions;

using Microsoft.Data.SqlClient;

namespace Ark.Tools.Core.Tests;

/// <summary>
/// Guards the Microsoft.Data.SqlClient.Extensions.Azure reference: SqlClient 8 finds the Entra ID provider by reflection.
/// </summary>
[TestClass]
public class SqlClientEntraIdTests
{
    [TestMethod]
    public void EntraIdProviderIsRegistered()
    {
        SqlAuthenticationProvider.GetProvider(SqlAuthenticationMethod.ActiveDirectoryDefault).Should().NotBeNull();
    }
}
