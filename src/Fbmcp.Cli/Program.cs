// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Cli;
using Fbmcp.Config.Loading;

return CliApp.Run(args, Console.Out, Console.Error, LoadOptions.ProcessEnvironment());
