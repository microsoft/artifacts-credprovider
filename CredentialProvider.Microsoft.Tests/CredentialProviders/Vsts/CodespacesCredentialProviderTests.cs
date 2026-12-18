// Copyright (c) Microsoft. All rights reserved.
//
// Licensed under the MIT license.

#if NET6_0_OR_GREATER
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using NuGet.Protocol.Plugins;
using NuGetCredentialProvider.CredentialProviders.Vsts;
using NuGetCredentialProvider.Logging;
using NuGetCredentialProvider.Util;

namespace CredentialProvider.Microsoft.Tests.CredentialProviders.Vsts
{
    [TestClass]
    public sealed class CodespacesCredentialProviderTests
    {
        private static readonly Uri Feed = new Uri("https://pkgs.dev.azure.com/org/_packaging/feed/nuget/v3/index.json");
        private readonly Mock<ILogger> logger = new Mock<ILogger>();
        private IDisposable environmentLock;
        private string home;
        private string originalHome;
        private string originalCodespaces;
        private string originalAuthEnabled;
        private string originalEndpoints;

        [TestInitialize]
        public async Task InitializeAsync()
        {
            if (!OperatingSystem.IsLinux())
            {
                Assert.Inconclusive("The Codespaces helper is a Linux executable.");
            }

            environmentLock = await EnvironmentLock.WaitAsync();
            originalHome = Environment.GetEnvironmentVariable("HOME");
            originalCodespaces = Environment.GetEnvironmentVariable("CODESPACES");
            originalAuthEnabled = Environment.GetEnvironmentVariable(EnvUtil.CodespacesAuthEnvVar);
            originalEndpoints = Environment.GetEnvironmentVariable(EnvUtil.EndpointCredentials);
            home = Path.Combine(Path.GetTempPath(), $"codespaces auth {Guid.NewGuid():N}");
            Directory.CreateDirectory(home);
            Environment.SetEnvironmentVariable("HOME", home);
            Environment.SetEnvironmentVariable("CODESPACES", "true");
            Environment.SetEnvironmentVariable(EnvUtil.CodespacesAuthEnvVar, null);
            Environment.SetEnvironmentVariable(EnvUtil.EndpointCredentials, null);
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (environmentLock == null)
            {
                return;
            }

            using (environmentLock)
            {
                Environment.SetEnvironmentVariable("HOME", originalHome);
                Environment.SetEnvironmentVariable("CODESPACES", originalCodespaces);
                Environment.SetEnvironmentVariable(EnvUtil.CodespacesAuthEnvVar, originalAuthEnabled);
                Environment.SetEnvironmentVariable(EnvUtil.EndpointCredentials, originalEndpoints);
                if (Directory.Exists(home))
                {
                    Directory.Delete(home, recursive: true);
                }
            }
        }

        [TestMethod]
        public async Task HandleRequestAsync_InteractiveRestore_ReturnsHelperToken()
        {
            WriteHelper("test \"$#\" -eq 1 && test \"$1\" = get-access-token || exit 1\nprintf 'sample-token\\n'");
            using CodespacesCredentialProvider provider = new CodespacesCredentialProvider(logger.Object);

            Assert.IsTrue(await provider.CanProvideCredentialsAsync(Feed));
            GetAuthenticationCredentialsResponse result = await provider.HandleRequestAsync(
                new GetAuthenticationCredentialsRequest(Feed, false, false, false), CancellationToken.None);

            Assert.AreEqual(MessageResponseCode.Success, result.ResponseCode);
            Assert.AreEqual("EntraToken", result.Username);
            Assert.AreEqual("sample-token", result.Password);
            Assert.IsFalse(provider.IsCachable);
        }

        [TestMethod]
        [DataRow("http://pkgs.dev.azure.com/org/_packaging/feed/nuget/v3/index.json")]
        [DataRow("https://pkgs.dev.azure.com.example.org/org/_packaging/feed/nuget/v3/index.json")]
        public async Task HandleRequestAsync_UntrustedFeed_DoesNotStartHelper(string feedUrl)
        {
            WriteHelper("touch \"$HOME/invoked\"\necho sample-token");
            using CodespacesCredentialProvider provider = new CodespacesCredentialProvider(logger.Object);
            Uri feed = new Uri(feedUrl);

            Assert.IsFalse(await provider.CanProvideCredentialsAsync(feed));
            GetAuthenticationCredentialsResponse result = await provider.HandleRequestAsync(
                new GetAuthenticationCredentialsRequest(feed, false, false, false), CancellationToken.None);

            Assert.AreEqual(MessageResponseCode.NotFound, result.ResponseCode);
            Assert.IsFalse(File.Exists(Path.Combine(home, "invoked")));
        }

        [TestMethod]
        [DataRow(true, "true", null, null)]
        [DataRow(false, null, null, null)]
        [DataRow(false, "true", "false", null)]
        [DataRow(false, "true", null, "{\"endpointCredentials\":[]}")]
        public async Task HandleRequestAsync_WhenInvocationIsDisallowed_DoesNotStartHelper(
            bool nonInteractive, string codespaces, string enabled, string endpoints)
        {
            WriteHelper("touch \"$HOME/invoked\"\necho sample-token");
            Environment.SetEnvironmentVariable("CODESPACES", codespaces);
            Environment.SetEnvironmentVariable(EnvUtil.CodespacesAuthEnvVar, enabled);
            Environment.SetEnvironmentVariable(EnvUtil.EndpointCredentials, endpoints);
            using CodespacesCredentialProvider provider = new CodespacesCredentialProvider(logger.Object);

            GetAuthenticationCredentialsResponse result = await provider.HandleRequestAsync(
                new GetAuthenticationCredentialsRequest(Feed, false, nonInteractive, false), CancellationToken.None);

            Assert.AreEqual(MessageResponseCode.NotFound, result.ResponseCode);
            Assert.IsFalse(File.Exists(Path.Combine(home, "invoked")));
        }

        [TestMethod]
        [DataRow("echo secret-output; echo secret-stderr >&2; exit 1")]
        [DataRow("printf 'secret-output\\nextra line\\n'")]
        public async Task HandleRequestAsync_HelperFailsOrReturnsMultipleLines_FallsThroughWithoutLoggingOutput(string commands)
        {
            WriteHelper(commands);
            using CodespacesCredentialProvider provider = new CodespacesCredentialProvider(logger.Object);

            GetAuthenticationCredentialsResponse result = await provider.HandleRequestAsync(
                new GetAuthenticationCredentialsRequest(Feed, false, false, false), CancellationToken.None);

            Assert.AreEqual(MessageResponseCode.NotFound, result.ResponseCode);
            logger.Verify(log => log.Log(It.IsAny<NuGet.Common.LogLevel>(), It.IsAny<bool>(),
                It.Is<string>(message => message.Contains("secret-"))), Times.Never);
        }

        [TestMethod]
        public async Task HandleRequestAsync_HelperDoesNotExit_FallsThroughAfterDeadline()
        {
            WriteHelper("echo $$ > \"$HOME/helper-pid\"\nexec sleep 60");
            using CodespacesCredentialProvider provider = new CodespacesCredentialProvider(logger.Object);
            using CancellationTokenSource cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(25));

            GetAuthenticationCredentialsResponse result = await provider.HandleRequestAsync(
                new GetAuthenticationCredentialsRequest(Feed, false, false, false), cancellation.Token)
                .WaitAsync(cancellation.Token);

            Assert.IsTrue(File.Exists(Path.Combine(home, "helper-pid")));
            Assert.AreEqual(MessageResponseCode.NotFound, result.ResponseCode);
            logger.Verify(log => log.Log(NuGet.Common.LogLevel.Verbose, It.IsAny<bool>(),
                It.Is<string>(message => message.Contains("timed out"))), Times.Once);
        }

        private void WriteHelper(string commands)
        {
            if (!OperatingSystem.IsLinux())
            {
                throw new PlatformNotSupportedException();
            }

            string path = Path.Combine(home, "ado-auth-helper");
            File.WriteAllText(path, $"#!/bin/sh\n{commands}\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
    }
}
#endif
