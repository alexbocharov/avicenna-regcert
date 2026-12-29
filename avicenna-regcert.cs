// Copyright (c) Alexander Bocharov. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.

#:sdk Microsoft.NET.Sdk
#:package System.CommandLine@2.0.0-rc.2.25502.107
#:package Spectre.Console@0.52.1-preview.0.4
#:package Oracle.ManagedDataAccess.Core@23.26.0
#:package System.Security.Cryptography.Pkcs@11.0.0

using System.CommandLine;
using System.Data;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using Oracle.ManagedDataAccess.Client;

using Spectre.Console;
using Spectre.Console.Extensions;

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

Option<string> inputOption = new("--input-directory", "--input-dir", "--input", "-i")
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
    var input = parseResult.GetValue(inputOption)!;

    string connectionString = $"User Id={user};Password={password};Data Source={dataSource};";
    AnsiConsole.MarkupLine($"[yellow]Using connection string:[/] {connectionString.Replace(password, new string('*', password.Length))}");

    // Connect to the Oracle database
    using OracleConnection connection = new(connectionString);
    await AnsiConsole.Status()
        .Spinner(Spinner.Known.Dots)
        .StartAsync("Connecting to the database...", async ctx =>
        {
            await connection.OpenAsync();
            AnsiConsole.MarkupLine("[green]Connected to the database successfully.[/]");
        });

    // Retrieve dictionary versions from the database
    List<long> versions = [];
    await AnsiConsole.Status()
        .Spinner(Spinner.Known.Dots)
        .StartAsync("Retrieving dictionary versions...", async ctx =>
        {
            using OracleCommand command = connection.CreateCommand();
            command.CommandText = """SELECT DISTINCT VERSION FROM COMPVERLIST WHERE UNITCODE = 'RRMOEquipmentModel'""";
            using OracleDataReader reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                versions.Add(reader.GetInt64(0));
            }
            AnsiConsole.MarkupLine($"[green]Retrieved {versions.Count} dictionary versions from the database.[/]");
        });

    foreach (var zipFile in GetZipFiles(input))
    {
        AnsiConsole.MarkupLine($"Processing file: [yellow]{zipFile}[/]");

        using var zipArchive = ZipFile.OpenRead(zipFile);
        var jsonEntry = zipArchive.Entries.FirstOrDefault(entry => entry.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
        if (jsonEntry == null)
        {
            AnsiConsole.MarkupLine("[red]Error: No JSON file found in the ZIP archive.[/]");
            continue;
        }

        using var jsonStream = jsonEntry.Open();
        var dataDictionary = await JsonSerializer.DeserializeAsync<DataDictionary>(jsonStream, JsonSourceGenerationContext.Default.DataDictionary);
        if (dataDictionary == null || dataDictionary.Records.Length == 0)
        {
            AnsiConsole.MarkupLine("[yellow]Warning: No records found in the JSON file.[/]");
            continue;
        }

        int totalRecords = dataDictionary.Records.Length;

        AnsiConsole.MarkupLine($"[blue]Found {totalRecords} records.[/]");

        await AnsiConsole.Status()
            .Spinner(Spinner.Known.Dots)
            .StartAsync("Loading records into the temporary table...", async ctx =>
            {
                DataTable dataTable = new();
                dataTable.Columns.Add("VERSION", typeof(long));
                dataTable.Columns.Add("ID", typeof(long));
                dataTable.Columns.Add("ID_RU", typeof(string));
                dataTable.Columns.Add("ID_MODEL", typeof(string));
                dataTable.Columns.Add("STATUS_RU", typeof(string));
                dataTable.Columns.Add("LABEL_RU", typeof(string));
                dataTable.Columns.Add("STATUS", typeof(string));
                dataTable.Columns.Add("LABEL", typeof(string));
                dataTable.Columns.Add("DT_FROM", typeof(DateTime));
                dataTable.Columns.Add("DT_TO", typeof(DateTime));
                dataTable.Columns.Add("REG_NUMBER", typeof(string));
                dataTable.Columns.Add("REG_DATE", typeof(DateTime));
                dataTable.Columns.Add("REG_DATE_END", typeof(DateTime));
                dataTable.Columns.Add("PRODUCER", typeof(string));
                dataTable.Columns.Add("PROD_OKSM_ID", typeof(long));
                dataTable.Columns.Add("PROD_COUNTRY", typeof(string));
                dataTable.Columns.Add("OKP", typeof(string));
                dataTable.Columns.Add("CLASS", typeof(string));
                dataTable.Columns.Add("KIND", typeof(string));

                foreach (var version in versions)
                {
                    AnsiConsole.MarkupLine($"Processing version: [yellow]{version}[/]");

                    foreach (var record in dataDictionary.Records)
                    {
                        dataTable.Rows.Add(
                            version,
                            record.Id,
                            record.IdRu,
                            record.IdModel,
                            record.StatusRu,
                            record.LabelRu,
                            record.Status,
                            record.Label,
                            record.DtFrom,
                            record.DtTo,
                            record.RegistrationNumber,
                            record.RegistrationDate,
                            record.RegistrationDateEnd,
                            record.Producer,
                            record.ProducerOksmId,
                            record.ProducerCountry,
                            record.Okp,
                            record.Class,
                            record.Kind);
                    }
                }

                using OracleBulkCopy bulkCopy = new(connection)
                {
                    DestinationTableName = "RRMOEQPMODEL_TMP",
                    BatchSize = 50000,
                    BulkCopyTimeout = 0,
                    BulkCopyOptions = OracleBulkCopyOptions.UseInternalTransaction
                };
                bulkCopy.WriteToServer(dataTable);

                using OracleCommand countCommand = connection.CreateCommand();
                countCommand.CommandText = """SELECT COUNT(*) FROM RRMOEQPMODEL_TMP""";
                using OracleDataReader countReader = await countCommand.ExecuteReaderAsync();
                if (await countReader.ReadAsync())
                {
                    int count = countReader.GetInt32(0);
                    AnsiConsole.MarkupLine($"[green]Loaded {count} records into the temporary table.[/]");
                }
            });

        int batchSize = 50000;

        long minId = dataDictionary.Records.Min(r => r.Id);
        long currentId = minId;
        long maxId = dataDictionary.Records.Max(r => r.Id);

        await AnsiConsole.Progress()
            .AutoClear(false)
            .Columns(
                new TaskDescriptionColumn(),
                new ProgressBarColumn(),
                new PercentageColumn(),
                new RemainingTimeColumn(),
                new ElapsedTimeColumn(),
                new SpinnerColumn()
            )
            .StartAsync(async ctx =>
            {
                var task = ctx.AddTask("Synchronizing records...", maxValue: maxId - minId + 1);

                while (currentId <= maxId)
                {
                    long endId = currentId + batchSize - 1;
                    if (endId > maxId) endId = maxId;

                    using OracleCommand syncCommand = connection.CreateCommand();
                    syncCommand.CommandText = """
                        MERGE INTO RRMOEQPMODEL T
                        USING (
                            SELECT *
                            FROM RRMOEQPMODEL_TMP V
                            WHERE V.ID BETWEEN :startId AND :endId
                        ) S
                        ON (T.VERSION = S.VERSION AND T.ID = S.ID)
                        WHEN MATCHED THEN
                        UPDATE SET
                            T.ID_RU = S.ID_RU,
                            T.ID_MODEL = S.ID_MODEL,
                            T.STATUS_RU = S.STATUS_RU,
                            T.LABEL_RU = S.LABEL_RU,
                            T.STATUS = S.STATUS,
                            T.LABEL = S.LABEL,
                            T.DT_FROM = S.DT_FROM,
                            T.DT_TO = S.DT_TO,
                            T.REG_NUMBER = S.REG_NUMBER,
                            T.REG_DATE = S.REG_DATE,
                            T.REG_DATE_END = S.REG_DATE_END,
                            T.PRODUCER = S.PRODUCER,
                            T.PROD_OKSM_ID = S.PROD_OKSM_ID,
                            T.PROD_COUNTRY = S.PROD_COUNTRY,
                            T.OKP = S.OKP,
                            T.CLASS = S.CLASS,
                            T.KIND = S.KIND
                        WHEN NOT MATCHED THEN
                        INSERT (RN, VERSION, ID, ID_RU, ID_MODEL, STATUS_RU, LABEL_RU, STATUS, LABEL,
                                DT_FROM, DT_TO, REG_NUMBER, REG_DATE, REG_DATE_END,
                                PRODUCER, PROD_OKSM_ID, PROD_COUNTRY, OKP, CLASS, KIND)
                        VALUES (GEN_ID, S.VERSION, S.ID, S.ID_RU, S.ID_MODEL, S.STATUS_RU, S.LABEL_RU,
                                S.STATUS, S.LABEL, S.DT_FROM, S.DT_TO, S.REG_NUMBER, S.REG_DATE,
                                S.REG_DATE_END, S.PRODUCER, S.PROD_OKSM_ID, S.PROD_COUNTRY,
                                S.OKP, S.CLASS, S.KIND)
                    """;

                    syncCommand.Parameters.Add(new OracleParameter("startId", currentId));
                    syncCommand.Parameters.Add(new OracleParameter("endId", endId));

                    int affectedRows = await syncCommand.ExecuteNonQueryAsync();

                    // обновляем прогресс
                    task.Increment(endId - currentId + 1);
                    task.Description = $"Synchronizing IDs {currentId}-{endId} ({affectedRows} affected)";

                    currentId = endId + 1;
                }
            });
    
        await AnsiConsole.Status()
            .Spinner(Spinner.Known.Dots)
            .StartAsync("Truncating temporary table...", async ctx =>
            {
                using OracleCommand truncateCommand = connection.CreateCommand();
                truncateCommand.CommandText = """TRUNCATE TABLE RRMOEQPMODEL_TMP""";
                await truncateCommand.ExecuteNonQueryAsync();
                AnsiConsole.MarkupLine("[green]Temporary table truncated.[/]");
            });
        
        AnsiConsole.MarkupLine("[green]Synchronization completed.[/]");
    }

    return 0;
});

ParseResult parseResult = rootCommand.Parse(args);
return await parseResult.InvokeAsync();

static string ReadPassword()
    => AnsiConsole.Prompt(
        new TextPrompt<string>("Enter your [yellow]password[/]:")
            .PromptStyle("grey")
            .Secret());

static IEnumerable<string> GetZipFiles(string inputDirectory)
{
    if (!Directory.Exists(inputDirectory))
    {
        AnsiConsole.MarkupLine($"[red]Error: The directory '{inputDirectory}' does not exist.[/]");
        yield break;
    }

    Regex zipFilePattern = new(@"^1\.2\.643\.5\.1\.13\.13\.99\.2\.538_(?<num>[0-9]+(\.[0-9]+)?)_json\.zip$", RegexOptions.Compiled);
    var zipFiles = Directory.GetFiles(inputDirectory, "*.zip")
        .Select(path => new FileInfo(path))
        .Where(file => zipFilePattern.IsMatch(file.Name))
        .OrderBy(file =>
        {
            var match = zipFilePattern.Match(file.Name);
            return Version.Parse(match.Groups["num"].Value);
        })
        .Select(file => file.FullName)
        .ToList();
        
    foreach (var zipFile in zipFiles)
    {
        yield return zipFile;
    }
}

record DataDictionary(
    [property: JsonPropertyName("records")] RecordItem[] Records);

record RecordItem(
    [property: JsonPropertyName("ID")] long Id,
    [property: JsonPropertyName("ID_RU")] string? IdRu,
    [property: JsonPropertyName("ID_Model")] string? IdModel,
    [property: JsonPropertyName("Status_RU")] string? StatusRu,
    [property: JsonPropertyName("Label_RU")] string? LabelRu,
    [property: JsonPropertyName("Status")] string? Status,
    [property: JsonPropertyName("Label")] string? Label,
    [property: JsonPropertyName("Dt_from")] DateTime? DtFrom,
    [property: JsonPropertyName("Dt_to")] DateTime? DtTo,
    [property: JsonPropertyName("Registration_number")] string? RegistrationNumber,
    [property: JsonPropertyName("Registration_date")] DateTime? RegistrationDate,
    [property: JsonPropertyName("Registration_date_end")] DateTime? RegistrationDateEnd,
    [property: JsonPropertyName("Producer")] string? Producer,
    [property: JsonPropertyName("Producer_oksm_id")] long? ProducerOksmId,
    [property: JsonPropertyName("Producer_country")] string? ProducerCountry,
    [property: JsonPropertyName("OKP")] string? Okp,
    [property: JsonPropertyName("Class")] string? Class,
    [property: JsonPropertyName("Kind")] string? Kind);

internal class DateTimeConverter : JsonConverter<DateTime>
{
    private const string Format = "dd.MM.yyyy";

    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return DateTime.ParseExact(reader.GetString()!, Format, CultureInfo.InvariantCulture);
    }

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToString(Format));
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, Converters = [typeof(DateTimeConverter)])]
[JsonSerializable(typeof(DataDictionary))]
internal partial class JsonSourceGenerationContext : JsonSerializerContext
{
}
