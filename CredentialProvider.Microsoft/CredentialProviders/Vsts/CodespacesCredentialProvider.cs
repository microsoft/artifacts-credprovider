// Copyright (c) Microsoft. All rights reserved.
//
// Licensed under the MIT license.

using System;
using System.Threading;
using System.Threading.Tasks;
#if NET6_0_OR_GREATER
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using NuGetCredentialProvider.Util;
#endif
using NuGet.Protocol.Plugins;
using NuGetCredentialProvider.Logging;

namespace NuGetCredentialProvider.CredentialProviders.Vsts
{
    public sealed class CodespacesCredentialProvider : CredentialProviderBase
    {
        public CodespacesCredentialProvider(ILogger logger)
            : base(logger)
        {
        }

        protected override string LoggingName => nameof(CodespacesCredentialProvider);

        // The helper owns access token freshness; don't persist its short-lived bearer token.
        public override bool IsCachable => false;

        public override Task<bool> CanProvideCredentialsAsync(Uri uri)
        {
            return Task.FromResult(GetHelperPath(uri) != null);
        }

        private static string GetHelperPath(Uri uri)
        {
#if NET6_0_OR_GREATER
            if (OperatingSystem.IsLinux() &&
                string.Equals(Environment.GetEnvironmentVariable("CODESPACES"), "true", StringComparison.OrdinalIgnoreCase) &&
                EnvUtil.CodespacesAuthEnabled() &&
                !EnvUtil.HasBuildTaskCredentialConfiguration() &&
                VstsEndpointPolicy.IsTrustedFeedEndpoint(uri))
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (Path.IsPathFullyQualified(home))
                {
                    string path = Path.Combine(home, "ado-auth-helper");
                    if (File.Exists(path))
                    {
                        return path;
                    }
                }
            }
#endif
            return null;
        }

        public override Task<GetAuthenticationCredentialsResponse> HandleRequestAsync(
            GetAuthenticationCredentialsRequest request, CancellationToken cancellationToken)
        {
#if NET6_0_OR_GREATER
            string path = GetHelperPath(request.Uri);
            if (path != null && !request.IsNonInteractive)
            {
                return GetCredentialsAsync(path, cancellationToken);
            }
#endif
            return Task.FromResult(NotFoundGetAuthenticationCredentialsResponse);
        }

#if NET6_0_OR_GREATER
        private async Task<GetAuthenticationCredentialsResponse> GetCredentialsAsync(
            string helperPath, CancellationToken cancellationToken)
        {
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            cancellationToken.ThrowIfCancellationRequested();

            using Process helper = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = helperPath,
                    Arguments = "get-access-token",
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                },
            };

            try
            {
                helper.Start();
                helper.StandardInput.Close();
                Task<string> stdout = helper.StandardOutput.ReadToEndAsync();
                // The helper's output may contain credentials, including on failure.
                Task discardStderr = helper.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
                await Task.WhenAll(stdout, discardStderr, helper.WaitForExitAsync(deadline.Token)).WaitAsync(deadline.Token);

                if (helper.ExitCode != 0)
                {
                    Verbose(string.Format(Resources.CodespacesHelperExitCode, helper.ExitCode));
                }
                else
                {
                    string token = (await stdout).Trim();
                    if (token.Length > 0 && !token.Any(char.IsWhiteSpace))
                    {
                        return new GetAuthenticationCredentialsResponse(
                            "EntraToken", token, message: null, authenticationTypes: ["Basic"],
                            responseCode: MessageResponseCode.Success);
                    }

                    Verbose(Resources.CodespacesHelperInvalidOutput);
                }
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                try
                {
                    if (!helper.HasExited)
                    {
                        helper.Kill(entireProcessTree: true);
                    }
                }
                catch (InvalidOperationException) when (helper.HasExited)
                {
                    // The helper exited between HasExited and Kill.
                }
                catch (Win32Exception)
                {
                    Verbose(Resources.CodespacesHelperStopFailed);
                }

                cancellationToken.ThrowIfCancellationRequested();
                Verbose(Resources.CodespacesHelperTimedOut);
            }
            catch (Win32Exception)
            {
                Verbose(Resources.CodespacesHelperExecutionFailed);
            }
            catch (IOException)
            {
                Verbose(Resources.CodespacesHelperExecutionFailed);
            }

            return NotFoundGetAuthenticationCredentialsResponse;
        }
#endif
    }
}
