// Copyright (c) Alexander Bocharov. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.

#:sdk Microsoft.NET.Sdk
#:package System.CommandLine@2.0.0-rc.1.25451.107
#:package Spectre.Console@0.52.1-preview.0.4
#:package Oracle.ManagedDataAccess.Core@23.26.0

using System.CommandLine;

using Spectre.Console;

Option<string> userOption = new("--user", "-u")
{
    Description = "User name for the database connection."
};

Option<string> passwordOption = new("--password", "-p")
{
    Description = "Password for the database connection."
};

Option<string> dataSourceOption = new("--data-source", "-d")
{
    Description = "Data source (TNS alias) for the database connection."
};

Option<string> inputOption = new("--input", "-i")
{
    Description = "Path to the directory containing the downloaded ZIP archive.",
    DefaultValueFactory = parseResult => Environment.CurrentDirectory
};

RootCommand rootCommand = new("avicenna-regcert - A utility for parsing and synchronizing the Roszdravnadzor classification dictionary.")
{
    userOption,
    passwordOption,
    dataSourceOption,
    inputOption
};

rootCommand.TreatUnmatchedTokensAsErrors = true;

rootCommand.SetAction(async (parseResult) =>
{
    var user = parseResult.GetValue(userOption);
    var password = parseResult.GetValue(passwordOption) ?? ReadPassword();
    var dataSource = parseResult.GetValue(dataSourceOption);
    var input = parseResult.GetValue(inputOption);
});

var invokeConfig = new InvocationConfiguration()
{
    EnableDefaultExceptionHandler = true,
    // HACK: Workaround until we get 10.0 RC2: https://github.com/dotnet/command-line-api/pull/2674/files
    ProcessTerminationTimeout = TimeSpan.FromSeconds(2)
};

ParseResult parseResult = rootCommand.Parse(args);
return await parseResult.InvokeAsync(invokeConfig);

static string ReadPassword()
    => AnsiConsole.Prompt(
        new TextPrompt<string>("Enter your [yellow]password[/]:")
            .PromptStyle("grey")
            .Secret());