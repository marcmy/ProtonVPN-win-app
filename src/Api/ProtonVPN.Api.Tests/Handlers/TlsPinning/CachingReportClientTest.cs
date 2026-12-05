/*
 * Copyright (c) 2026 Proton AG
 *
 * This file is part of ProtonVPN.
 *
 * ProtonVPN is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * ProtonVPN is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with ProtonVPN.  If not, see <https://www.gnu.org/licenses/>.
 */

using System;
using System.Collections.Generic;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProtonVPN.Api.Handlers.TlsPinning;

namespace ProtonVPN.Api.Tests.Handlers.TlsPinning
{
    [TestClass]
    public class CachingReportClientTest
    {
        private static readonly Uri _uri = new("https://vpn-api.proton.me/");

        [TestMethod]
        public void Send_ShouldForwardEachDistinctChainOnce()
        {
            RecordingReportClient origin = new();
            CachingReportClient client = new(origin);

            client.Send(CreateReport("chain-a"));
            client.Send(CreateReport("chain-a"));
            client.Send(CreateReport("chain-b"));

            origin.Sent.Should().HaveCount(2);
        }

        [TestMethod]
        public void Value_ShouldCarryChainHash()
        {
            ReportBody first = CreateReport("chain-a");
            ReportBody second = CreateReport("chain-b");

            first.Hash().Should().NotBeNullOrEmpty();
            first.Hash().Should().NotBe(second.Hash());
            first.Hash().Should().Be(CreateReport("chain-a").Hash());
        }

        private static ReportBody CreateReport(string cert)
        {
            return new ReportBody(new List<string>(), _uri, new List<string> { cert }).Value();
        }

        private class RecordingReportClient : IReportClient
        {
            public List<ReportBody> Sent { get; } = new();

            public void Send(ReportBody body)
            {
                Sent.Add(body);
            }
        }
    }
}
