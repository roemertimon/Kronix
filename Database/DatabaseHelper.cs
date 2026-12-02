using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using Microsoft.Data.Sqlite;
using Kronix.Logging;

namespace Kronix.Database;

public class DatabaseHelper
{
    public class Customer
    {
        public string ClientNumber { get; set; } = string.Empty;
        public string FirstName { get; set; } = string.Empty;
        public string LastName { get; set; } = string.Empty;
        public string Company { get; set; } = string.Empty;
        public string Street { get; set; } = string.Empty;
        public string PostalCode { get; set; } = string.Empty;
        public string City { get; set; } = string.Empty;
        public string PhoneNumber { get; set; } = string.Empty;
        public decimal? HourlyRate { get; set; }

        public string DisplayName => $"{FirstName} {LastName}".Trim();
    }

    public class Employee
    {
        public string EmployeeNumber { get; set; } = string.Empty;
        public string FirstName { get; set; } = string.Empty;
        public string LastName { get; set; } = string.Empty;
        public string DisplayName => $"{FirstName} {LastName}".Trim();
        public string DisplayLabel => $"{EmployeeNumber} · {DisplayName}";
    }

    // Model class for time log entries
    public class TimeLog
    {
        public int Id { get; set; }
        public string? ClientNumber { get; set; }
        public string? EmployeeNumber { get; set; }
        public DateTime? StartTime { get; set; }
        public DateTime? EndTime { get; set; }
        public DateTime? StartTimeUtc { get; set; }
        public DateTime? EndTimeUtc { get; set; }
        public bool IsBilled { get; set; }
        public string? Notes { get; set; }

        // Berechnete Dauer zwischen StartTime und EndTime
        public TimeSpan? Duration
        {
            get
            {
                if (StartTimeUtc.HasValue && EndTimeUtc.HasValue)
                {
                    return EndTimeUtc.Value - StartTimeUtc.Value;
                }

                if (StartTime.HasValue && EndTime.HasValue)
                {
                    return EndTime.Value - StartTime.Value;
                }

                return null;
            }
        }

        public string DurationText => Duration is TimeSpan duration
            ? $"{(int)duration.TotalHours:00}:{duration.Minutes:00}"
            : string.Empty;

        public TimeSpan GetOpenDuration(DateTimeOffset now)
        {
            if (StartTimeUtc is DateTime startTimeUtc)
            {
                return now.UtcDateTime - startTimeUtc;
            }

            return StartTime is DateTime startTime ? now.LocalDateTime - startTime : TimeSpan.Zero;
        }
    }

    private string _connectionString;
    private readonly Action<string>? _reportStatus;
    private readonly string _databasePathSettingPath;
    private readonly string _currentEmployeePath;
    private readonly string _workstationId;
    private bool _isDatabaseInitialized;
    private bool _hasActiveTimeLog;
    public string? InitializationError { get; private set; }
    public string DatabasePath { get; private set; } = string.Empty;

    public DatabaseHelper(
        Action<string>? reportStatus = null,
        string? databasePathSettingPath = null,
        string? workstationId = null)
    {
        _reportStatus = reportStatus;
        _databasePathSettingPath = databasePathSettingPath ?? GetDatabaseConfigurationPath();
        string settingsDirectory = Path.GetDirectoryName(Path.GetFullPath(_databasePathSettingPath))
            ?? throw new InvalidOperationException("Der Speicherort der lokalen Einstellungen ist ungültig.");
        _currentEmployeePath = Path.Combine(
            settingsDirectory, "current-employee.txt");
        _workstationId = string.IsNullOrWhiteSpace(workstationId)
            ? GetOrCreateWorkstationId(settingsDirectory)
            : workstationId.Trim();
        _reportStatus?.Invoke("Datenbankdatei wird gesucht …");
        string? configuredDbPath = GetConfiguredDatabasePath(_databasePathSettingPath);
        string dbPath;
        SqliteOpenMode openMode;
        if (!string.IsNullOrWhiteSpace(configuredDbPath))
        {
            dbPath = Path.GetFullPath(configuredDbPath);
            openMode = SqliteOpenMode.ReadWrite;
            if (!File.Exists(dbPath))
            {
                AppLogger.Error("database.configured_file_missing",
                    "The configured database file is missing. Startup will not silently switch to another database.");
            }
        }
        else
        {
            dbPath = GetOrCreateUserDatabasePath();
            openMode = SqliteOpenMode.ReadWriteCreate;
        }

        DatabasePath = System.IO.Path.GetFullPath(dbPath);
        _connectionString = BuildConnectionString(DatabasePath, openMode);

        AppLogger.Information("database.startup_open", "Opening the selected database.");
        _reportStatus?.Invoke("Datenbankverbindung wird geprüft …");
        InitializeDatabase();
        _connectionString = BuildConnectionString(DatabasePath, SqliteOpenMode.ReadWrite);
        if (_isDatabaseInitialized)
        {
            _reportStatus?.Invoke("Offene Zeiteinträge werden geprüft …");
            try
            {
                CloseOpenTimeLogs(DateTime.Now, DateTimeOffset.Now);
            }
            catch (Exception ex)
            {
                _isDatabaseInitialized = false;
                InitializationError = $"Offene Zeiteinträge konnten nicht abgeschlossen werden: {ex.Message}";
                AppLogger.Error("timelog.recovery_failed",
                    "Could not recover unfinished time entries during startup.", ex);
            }
        }
    }

    private static string GetOrCreateUserDatabasePath()
    {
        string userDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kronix");
        Directory.CreateDirectory(userDirectory);
        string userDatabasePath = Path.Combine(userDirectory, "kundenDaten.sqlite");
        if (File.Exists(userDatabasePath))
        {
            return userDatabasePath;
        }

        string baseDirectory = AppContext.BaseDirectory;
        string resourceDatabasePath = Path.Combine(baseDirectory, "Resources", "kundenDaten.sqlite");
        string topLevelDatabasePath = Path.Combine(baseDirectory, "kundenDaten.sqlite");
        string? sourcePath = File.Exists(resourceDatabasePath) ? resourceDatabasePath
            : File.Exists(topLevelDatabasePath) ? topLevelDatabasePath
            : null;

        if (sourcePath is null)
        {
            AppLogger.Warning("database.seed_missing",
                "No bundled database was found; a new database will be created in the user data folder.");
            return userDatabasePath;
        }

        string temporaryPath = Path.Combine(userDirectory, $"kundenDaten-{Guid.NewGuid():N}.sqlite");
        try
        {
            using (var source = new SqliteConnection(BuildConnectionString(
                       sourcePath, SqliteOpenMode.ReadOnly, pooling: false)))
            using (var destination = new SqliteConnection(BuildConnectionString(
                       temporaryPath, SqliteOpenMode.ReadWriteCreate, pooling: false)))
            {
                source.Open();
                destination.Open();
                source.BackupDatabase(destination);
            }

            try
            {
                File.Move(temporaryPath, userDatabasePath);
            }
            catch (IOException) when (File.Exists(userDatabasePath))
            {
                File.Delete(temporaryPath);
            }

            AppLogger.Information("database.seed_copied",
                "Copied the bundled database into the user data folder.");
            return userDatabasePath;
        }
        catch
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }

            throw;
        }
    }

    private void InitializeDatabase()
    {
        try
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            _reportStatus?.Invoke("Tabellen werden vorbereitet …");
            EnsureSchema(connection);

            _isDatabaseInitialized = true;
            AppLogger.Information("database.initialized", "Database schema check completed.");
        }
        catch (Exception ex)
        {
            _isDatabaseInitialized = false;
            InitializationError = ex.Message;
            AppLogger.Error("database.initialization_failed", "Could not initialize the selected database.", ex);
        }
    }

    private static void EnsureSchema(SqliteConnection connection)
    {
        const string createTableQuery = @"
                CREATE TABLE IF NOT EXISTS TimeLogs (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        ClientNumber TEXT NOT NULL,
                        StartTime TEXT,
                        EndTime TEXT,
                        IsBilled INTEGER NOT NULL DEFAULT 0,
                        Notes TEXT
                )";

        using (var command = new SqliteCommand(createTableQuery, connection))
        {
            command.ExecuteNonQuery();
        }

        const string createCustomersQuery = @"
            CREATE TABLE IF NOT EXISTS Customers (
                ClientNumber TEXT PRIMARY KEY NOT NULL,
                FirstName TEXT NOT NULL DEFAULT '',
                LastName TEXT NOT NULL DEFAULT '',
                Company TEXT NOT NULL DEFAULT '',
                Street TEXT NOT NULL DEFAULT '',
                PostalCode TEXT NOT NULL DEFAULT '',
                City TEXT NOT NULL DEFAULT '',
                PhoneNumber TEXT NOT NULL DEFAULT '',
                HourlyRate REAL
            )";
        using (var command = new SqliteCommand(createCustomersQuery, connection))
        {
            command.ExecuteNonQuery();
        }

        bool hasCustomerHourlyRate = false;
        using (var command = new SqliteCommand("PRAGMA table_info(Customers)", connection))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), "HourlyRate", StringComparison.OrdinalIgnoreCase))
                {
                    hasCustomerHourlyRate = true;
                    break;
                }
            }
        }

        if (!hasCustomerHourlyRate)
        {
            using var migration = new SqliteCommand("ALTER TABLE Customers ADD COLUMN HourlyRate REAL", connection);
            migration.ExecuteNonQuery();
        }

        const string createEmployeesQuery = @"
            CREATE TABLE IF NOT EXISTS Employees (
                EmployeeNumber TEXT PRIMARY KEY COLLATE NOCASE NOT NULL,
                FirstName TEXT NOT NULL DEFAULT '',
                LastName TEXT NOT NULL DEFAULT ''
            )";
        using (var command = new SqliteCommand(createEmployeesQuery, connection))
        {
            command.ExecuteNonQuery();
        }

        using (var command = new SqliteCommand(
                   "CREATE TABLE IF NOT EXISTS AppSettings (SettingKey TEXT PRIMARY KEY NOT NULL, SettingValue TEXT NOT NULL)",
                   connection))
        {
            command.ExecuteNonQuery();
        }

        using (var command = new SqliteCommand(
                   "INSERT OR IGNORE INTO Customers (ClientNumber) SELECT DISTINCT ClientNumber FROM TimeLogs WHERE ClientNumber IS NOT NULL AND TRIM(ClientNumber) <> ''",
                   connection))
        {
            command.ExecuteNonQuery();
        }

        bool hasBilledColumn = false;
        bool hasNotesColumn = false;
        bool hasEmployeeNumberColumn = false;
        bool hasWorkstationIdColumn = false;
        bool hasStartTimeUtcColumn = false;
        bool hasEndTimeUtcColumn = false;
        using (var command = new SqliteCommand("PRAGMA table_info(TimeLogs)", connection))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), "IsBilled", StringComparison.OrdinalIgnoreCase))
                {
                    hasBilledColumn = true;
                }
                else if (string.Equals(reader.GetString(1), "Notes", StringComparison.OrdinalIgnoreCase))
                {
                    hasNotesColumn = true;
                }
                else if (string.Equals(reader.GetString(1), "EmployeeNumber", StringComparison.OrdinalIgnoreCase))
                {
                    hasEmployeeNumberColumn = true;
                }
                else if (string.Equals(reader.GetString(1), "WorkstationId", StringComparison.OrdinalIgnoreCase))
                {
                    hasWorkstationIdColumn = true;
                }
                else if (string.Equals(reader.GetString(1), "StartTimeUtc", StringComparison.OrdinalIgnoreCase))
                {
                    hasStartTimeUtcColumn = true;
                }
                else if (string.Equals(reader.GetString(1), "EndTimeUtc", StringComparison.OrdinalIgnoreCase))
                {
                    hasEndTimeUtcColumn = true;
                }
            }
        }

        if (!hasBilledColumn)
        {
            using var migration = new SqliteCommand(
                "ALTER TABLE TimeLogs ADD COLUMN IsBilled INTEGER NOT NULL DEFAULT 0",
                connection);
            migration.ExecuteNonQuery();
        }

        if (!hasNotesColumn)
        {
            using var migration = new SqliteCommand(
                "ALTER TABLE TimeLogs ADD COLUMN Notes TEXT",
                connection);
            migration.ExecuteNonQuery();
        }

        if (!hasEmployeeNumberColumn)
        {
            using var migration = new SqliteCommand(
                "ALTER TABLE TimeLogs ADD COLUMN EmployeeNumber TEXT",
                connection);
            migration.ExecuteNonQuery();
        }

        if (!hasWorkstationIdColumn)
        {
            using var migration = new SqliteCommand(
                "ALTER TABLE TimeLogs ADD COLUMN WorkstationId TEXT",
                connection);
            migration.ExecuteNonQuery();
        }

        if (!hasStartTimeUtcColumn)
        {
            using var migration = new SqliteCommand(
                "ALTER TABLE TimeLogs ADD COLUMN StartTimeUtc TEXT",
                connection);
            migration.ExecuteNonQuery();
        }

        if (!hasEndTimeUtcColumn)
        {
            using var migration = new SqliteCommand(
                "ALTER TABLE TimeLogs ADD COLUMN EndTimeUtc TEXT",
                connection);
            migration.ExecuteNonQuery();
        }

        using (var command = new SqliteCommand(@"
            CREATE INDEX IF NOT EXISTS IX_Customers_ClientNumber ON Customers (ClientNumber COLLATE NOCASE);
            CREATE INDEX IF NOT EXISTS IX_TimeLogs_ClientNumber ON TimeLogs (ClientNumber COLLATE NOCASE);
            CREATE INDEX IF NOT EXISTS IX_TimeLogs_StartTime ON TimeLogs (StartTime DESC);
            CREATE INDEX IF NOT EXISTS IX_TimeLogs_OpenLogs ON TimeLogs (WorkstationId, EmployeeNumber) WHERE EndTime IS NULL;
            CREATE INDEX IF NOT EXISTS IX_TimeLogs_EmployeeNumber ON TimeLogs (EmployeeNumber COLLATE NOCASE);", connection))
        {
            command.ExecuteNonQuery();
        }

        AppLogger.Information("database.schema_ready", "Database schema check completed.");
    }

    public bool IsDatabaseInitialized()
    {
        return _isDatabaseInitialized;
    }

    public event EventHandler? DatabaseStateChanged;

    public bool TryRead<T>(Func<T> read, out T? result)
    {
        result = default;
        if (!_isDatabaseInitialized)
        {
            return false;
        }

        try
        {
            result = ExecuteWithLockRetry(read);
            return true;
        }
        catch (SqliteException ex)
        {
            AppLogger.Error("database.read_failed", "Could not read the active database.", ex);
            _isDatabaseInitialized = false;
            InitializationError = ex.Message;
            DatabaseStateChanged?.Invoke(this, EventArgs.Empty);
            return false;
        }
    }

    public List<Customer> GetAllCustomers()
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = new SqliteCommand(
            "SELECT ClientNumber, FirstName, LastName, Company, Street, PostalCode, City, PhoneNumber, HourlyRate FROM Customers ORDER BY ClientNumber COLLATE NOCASE",
            connection);
        using var reader = command.ExecuteReader();
        var customers = new List<Customer>();
        while (reader.Read())
        {
            customers.Add(ReadCustomer(reader));
        }

        return customers;
    }

    public List<string> GetNoteSuggestions(int limit = 500)
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = new SqliteCommand(
            @"SELECT TRIM(Notes) AS Note, MAX(StartTime) FROM TimeLogs
              WHERE Notes IS NOT NULL AND TRIM(Notes) <> '' AND INSTR(Notes, CHAR(10)) = 0
              GROUP BY TRIM(Notes) COLLATE NOCASE
              ORDER BY COUNT(*) DESC, MAX(StartTime) DESC
              LIMIT @limit",
            connection);
        command.Parameters.AddWithValue("@limit", limit);
        using var reader = command.ExecuteReader();
        var notes = new List<string>();
        while (reader.Read())
        {
            notes.Add(reader.GetString(0));
        }

        return notes;
    }

    public Customer? GetCustomer(string clientNumber)
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = new SqliteCommand(
            "SELECT ClientNumber, FirstName, LastName, Company, Street, PostalCode, City, PhoneNumber, HourlyRate FROM Customers WHERE ClientNumber = @number COLLATE NOCASE",
            connection);
        command.Parameters.AddWithValue("@number", clientNumber.Trim());
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadCustomer(reader) : null;
    }

    public int GetTimeLogCountForCustomer(string clientNumber)
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = new SqliteCommand(
            "SELECT COUNT(*) FROM TimeLogs WHERE ClientNumber = @number COLLATE NOCASE",
            connection);
        command.Parameters.AddWithValue("@number", clientNumber.Trim());
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public void DeleteCustomer(string clientNumber)
    {
        ExecuteWithLockRetry(() =>
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();

            using var countCommand = new SqliteCommand(
                "SELECT COUNT(*) FROM TimeLogs WHERE ClientNumber = @number COLLATE NOCASE",
                connection, transaction);
            countCommand.Parameters.AddWithValue("@number", clientNumber.Trim());
            int timeLogCount = Convert.ToInt32(countCommand.ExecuteScalar());
            if (timeLogCount > 0)
            {
                string entryLabel = timeLogCount == 1 ? "Zeiteintrag" : "Zeiteinträge";
                throw new InvalidOperationException(
                    $"Der Kunde kann nicht gelöscht werden, da ihm {timeLogCount} {entryLabel} zugeordnet sind. Löschen Sie zuerst alle zugehörigen Zeiteinträge.");
            }

            using var deleteCommand = new SqliteCommand(
                "DELETE FROM Customers WHERE ClientNumber = @number COLLATE NOCASE",
                connection, transaction);
            deleteCommand.Parameters.AddWithValue("@number", clientNumber.Trim());
            if (deleteCommand.ExecuteNonQuery() != 1)
            {
                throw new InvalidOperationException("Der Kunde wurde nicht gefunden.");
            }

            transaction.Commit();
        });
    }

    public void SaveCustomer(Customer customer, string? originalClientNumber = null)
    {
        if (string.IsNullOrWhiteSpace(customer.ClientNumber))
        {
            throw new ArgumentException("Die Kundennummer darf nicht leer sein.", nameof(customer));
        }

        ExecuteWithLockRetry(() =>
        {
            using var connection = OpenConnection();
            if (!string.IsNullOrWhiteSpace(originalClientNumber))
            {
                using var transaction = connection.BeginTransaction();
                using var updateCustomer = new SqliteCommand(
                    @"UPDATE Customers SET ClientNumber = @number, FirstName = @firstName, LastName = @lastName,
                        Company = @company, Street = @street, PostalCode = @postalCode, City = @city, PhoneNumber = @phone,
                        HourlyRate = @hourlyRate
                      WHERE ClientNumber = @original",
                    connection, transaction);
                AddCustomerParameters(updateCustomer, customer);
                updateCustomer.Parameters.AddWithValue("@original", originalClientNumber.Trim());
                if (updateCustomer.ExecuteNonQuery() != 1)
                {
                    throw new InvalidOperationException("Der Kunde wurde nicht gefunden.");
                }

                using var updateLogs = new SqliteCommand(
                    "UPDATE TimeLogs SET ClientNumber = @number WHERE ClientNumber = @original COLLATE NOCASE",
                    connection, transaction);
                updateLogs.Parameters.AddWithValue("@number", customer.ClientNumber.Trim());
                updateLogs.Parameters.AddWithValue("@original", originalClientNumber.Trim());
                updateLogs.ExecuteNonQuery();
                transaction.Commit();
                return;
            }

            using var command = new SqliteCommand(
                @"INSERT INTO Customers (ClientNumber, FirstName, LastName, Company, Street, PostalCode, City, PhoneNumber, HourlyRate)
                  VALUES (@number, @firstName, @lastName, @company, @street, @postalCode, @city, @phone, @hourlyRate)",
                connection);
            AddCustomerParameters(command, customer);
            command.ExecuteNonQuery();
        });
    }

    public int GetCustomerCount()
    {
        return GetCount("Customers");
    }

    public int GetTimeLogCount()
    {
        return GetCount("TimeLogs");
    }

    public long GetDatabaseSize()
    {
        long total = 0;
        foreach (string path in new[] { DatabasePath, DatabasePath + "-wal", DatabasePath + "-journal" })
        {
            if (File.Exists(path))
            {
                total += new FileInfo(path).Length;
            }
        }

        return total;
    }

    public bool HasOpenTimeLogs()
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = new SqliteCommand(
            "SELECT EXISTS(SELECT 1 FROM TimeLogs WHERE EndTime IS NULL)",
            connection);
        return Convert.ToInt32(command.ExecuteScalar()) != 0;
    }

    public string CheckDatabaseIntegrity(bool repairSchema)
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        if (repairSchema)
        {
            EnsureSchema(connection);
        }

        string result = RunIntegrityCheck(connection);
        if (string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
        {
            _isDatabaseInitialized = true;
            InitializationError = null;
            DatabaseStateChanged?.Invoke(this, EventArgs.Empty);
            AppLogger.Information("database.integrity_passed", "The database integrity check completed successfully.");
        }

        return result;
    }

    public void CreateAndSwitchToDatabase(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (File.Exists(fullPath))
        {
            throw new IOException("Am gewählten Speicherort existiert bereits eine Datei.");
        }

        EnsureCanSwitchDatabase();
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        bool createdFile = false;
        try
        {
            using (new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                createdFile = true;
            }

            using (var connection = new SqliteConnection(BuildConnectionString(fullPath, SqliteOpenMode.ReadWrite)))
            {
                connection.Open();
                EnsureSchema(connection);
            }

            SwitchToDatabase(fullPath);
        }
        catch
        {
            if (createdFile && File.Exists(fullPath))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(fullPath);
            }

            throw;
        }
    }

    public void SwitchToDatabase(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("Die Datenbankdatei wurde nicht gefunden.", fullPath);
        }

        EnsureCanSwitchDatabase();
        string connectionString = BuildConnectionString(fullPath, SqliteOpenMode.ReadWrite);
        using (var connection = new SqliteConnection(connectionString))
        {
            connection.Open();
            EnsureSchema(connection);
            string integrity = RunIntegrityCheck(connection);
            if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Die Datenbankprüfung ist fehlgeschlagen: {integrity}");
            }
        }

        string? currentEmployee;
        using (var employeeConnection = new SqliteConnection(connectionString))
        {
            employeeConnection.Open();
            currentEmployee = GetCurrentEmployeeNumber(employeeConnection);
        }

        CloseOpenTimeLogs(connectionString, DateTime.Now, DateTimeOffset.Now, currentEmployee, _workstationId);
        SaveConfiguredDatabasePath(fullPath);
        _connectionString = connectionString;
        DatabasePath = fullPath;
        _isDatabaseInitialized = true;
        _hasActiveTimeLog = false;
        InitializationError = null;
        DatabaseStateChanged?.Invoke(this, EventArgs.Empty);
        AppLogger.Information("database.switched", "The active database was changed and validated.");
    }

    public void ExportDatabaseArchive(string archivePath)
    {
        string fullArchivePath = Path.GetFullPath(archivePath);
        string archiveDirectory = Path.GetDirectoryName(fullArchivePath)
            ?? throw new InvalidOperationException("Der Speicherort der Sicherung ist ungültig.");
        string tempDatabasePath = Path.Combine(Path.GetTempPath(), $"Kronix-{Guid.NewGuid():N}.sqlite");
        string tempArchivePath = Path.Combine(
            archiveDirectory,
            $".{Path.GetFileName(fullArchivePath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var source = new SqliteConnection(_connectionString))
            using (var destination = new SqliteConnection(
                       BuildConnectionString(tempDatabasePath, SqliteOpenMode.ReadWriteCreate, pooling: false)))
            {
                source.Open();
                EnsureDatabaseIntegrity(source);
                destination.Open();
                source.BackupDatabase(destination);
                EnsureDatabaseIntegrity(destination);
            }

            using (var archive = ZipFile.Open(tempArchivePath, ZipArchiveMode.Create))
            {
                archive.CreateEntryFromFile(
                    tempDatabasePath,
                    Path.GetFileNameWithoutExtension(fullArchivePath) + ".sqlite");
            }

            File.Move(tempArchivePath, fullArchivePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempDatabasePath))
            {
                File.Delete(tempDatabasePath);
            }

            if (File.Exists(tempArchivePath))
            {
                File.Delete(tempArchivePath);
            }
        }
    }

    public void ImportDatabaseArchive(string archivePath, string destinationPath)
    {
        string fullPath = Path.GetFullPath(destinationPath);
        if (File.Exists(fullPath))
        {
            throw new IOException("Am gewählten Speicherort existiert bereits eine Datei. Bitte wählen Sie einen neuen Dateinamen.");
        }

        EnsureCanSwitchDatabase();
        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        ZipArchiveEntry? databaseEntry = null;
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (string.Equals(Path.GetExtension(entry.Name), ".sqlite", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetExtension(entry.Name), ".db", StringComparison.OrdinalIgnoreCase))
            {
                if (databaseEntry is not null)
                {
                    throw new InvalidDataException("Das Archiv enthält mehrere Datenbanken und ist nicht eindeutig.");
                }

                databaseEntry = entry;
            }
        }

        if (databaseEntry is null || databaseEntry.Length == 0 || databaseEntry.Length > 1_000_000_000)
        {
            throw new InvalidDataException("Das Archiv enthält keine gültige SQLite-Datenbank.");
        }

        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        bool createdFile = false;
        try
        {
            using (Stream input = databaseEntry.Open())
            using (var output = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                createdFile = true;
                input.CopyTo(output);
            }

            SwitchToDatabase(fullPath);
        }
        catch
        {
            if (createdFile && File.Exists(fullPath))
            {
                SqliteConnection.ClearAllPools();
                File.Delete(fullPath);
            }

            throw;
        }
    }

    public TimeLog? GetOpenTimeLog()
    {
        string? employeeNumber = GetCurrentEmployeeNumber();
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = new SqliteCommand(
            @"SELECT Id, ClientNumber, StartTime, EndTime, IsBilled, Notes, EmployeeNumber, StartTimeUtc, EndTimeUtc
              FROM TimeLogs
              WHERE EndTime IS NULL
                AND (WorkstationId = @workstation OR
                     (WorkstationId IS NULL AND EmployeeNumber = @employee COLLATE NOCASE))
              ORDER BY CASE WHEN WorkstationId = @workstation THEN 0 ELSE 1 END, StartTime DESC
              LIMIT 1",
            connection);
        command.Parameters.AddWithValue("@workstation", _workstationId);
        command.Parameters.AddWithValue("@employee", (object?)employeeNumber ?? DBNull.Value);
        using var reader = command.ExecuteReader();

        return reader.Read() ? ReadTimeLog(reader) : null;
    }

    // Method to start a time log entry (only adds start time)
    public int StartTimeLog(
        string clientNumber,
        DateTime startTime,
        string? notes = null,
        string? employeeNumber = null,
        DateTimeOffset? startInstant = null)
    {
        startTime = TruncateToMinute(startTime);
        DateTime startTimeUtc = startInstant?.UtcDateTime ?? ConvertLocalTimeToUtc(startTime);
        int timeLogId = ExecuteWithLockRetry(() =>
        {
            using var connection = OpenConnection();
            string resolvedEmployee = RequireEmployeeNumber(connection, employeeNumber);
            const string insertQuery = @"INSERT INTO TimeLogs
                (ClientNumber, StartTime, EndTime, Notes, EmployeeNumber, WorkstationId, StartTimeUtc)
                VALUES (@clientNumber, @startTime, NULL, @notes, @employeeNumber, @workstation, @startTimeUtc)";
            using SqliteCommand command = new SqliteCommand(insertQuery, connection);
            command.Parameters.AddWithValue("@clientNumber", clientNumber);
            command.Parameters.AddWithValue("@startTime", startTime.ToString("yyyy-MM-dd HH:mm:ss"));
            command.Parameters.AddWithValue("@notes", (object?)notes ?? DBNull.Value);
            command.Parameters.AddWithValue("@employeeNumber", resolvedEmployee);
            command.Parameters.AddWithValue("@workstation", _workstationId);
            command.Parameters.AddWithValue("@startTimeUtc", FormatUtcTimestamp(startTimeUtc));
            command.ExecuteNonQuery();
            using var idCommand = new SqliteCommand("SELECT last_insert_rowid()", connection);
            return Convert.ToInt32(idCommand.ExecuteScalar());
        });
        _hasActiveTimeLog = true;
        AppLogger.Information("timelog.started", "A time-tracking entry was started.");
        return timeLogId;
    }

    public int AddManualTimeLog(string clientNumber, DateTime startTime, DateTime endTime, string? notes,
        string? employeeNumber = null)
    {
        if (string.IsNullOrWhiteSpace(clientNumber))
        {
            throw new ArgumentException("Die Kundennummer darf nicht leer sein.", nameof(clientNumber));
        }

        startTime = TruncateToMinute(startTime);
        if (startTime > DateTime.Now.AddMinutes(5) || endTime > DateTime.Now.AddMinutes(5))
        {
            throw new ArgumentException("Ein manueller Zeiteintrag darf nicht in der Zukunft liegen.");
        }

        DateTime startTimeUtc = ConvertLocalTimeToUtc(startTime);
        DateTime endTimeUtc = ConvertLocalTimeToUtc(endTime);
        if (endTimeUtc < startTimeUtc)
        {
            throw new ArgumentException("Die Endzeit darf nicht vor der Startzeit liegen.", nameof(endTime));
        }

        DateTimeOffset normalizedEndInstant = RoundEndTime(
            new DateTimeOffset(startTimeUtc, TimeSpan.Zero),
            new DateTimeOffset(endTimeUtc, TimeSpan.Zero));
        endTimeUtc = normalizedEndInstant.UtcDateTime;
        endTime = normalizedEndInstant.LocalDateTime;
        return ExecuteWithLockRetry(() =>
        {
            using var connection = OpenConnection();
            string resolvedEmployee = RequireEmployeeNumber(connection, employeeNumber);
            using var command = new SqliteCommand(
                @"INSERT INTO TimeLogs
                  (ClientNumber, StartTime, EndTime, Notes, EmployeeNumber, StartTimeUtc, EndTimeUtc)
                  VALUES (@clientNumber, @startTime, @endTime, @notes, @employeeNumber, @startTimeUtc, @endTimeUtc)",
                connection);
            command.Parameters.AddWithValue("@clientNumber", clientNumber.Trim());
            command.Parameters.AddWithValue("@startTime", startTime.ToString("yyyy-MM-dd HH:mm:ss"));
            command.Parameters.AddWithValue("@endTime", endTime.ToString("yyyy-MM-dd HH:mm:ss"));
            command.Parameters.AddWithValue("@notes", (object?)notes ?? DBNull.Value);
            command.Parameters.AddWithValue("@employeeNumber", resolvedEmployee);
            command.Parameters.AddWithValue("@startTimeUtc", FormatUtcTimestamp(startTimeUtc));
            command.Parameters.AddWithValue("@endTimeUtc", FormatUtcTimestamp(endTimeUtc));
            command.ExecuteNonQuery();
            using var idCommand = new SqliteCommand("SELECT last_insert_rowid()", connection);
            return Convert.ToInt32(idCommand.ExecuteScalar());
        });
    }

    public DateTime UpdateOpenTimeLogStartTime(int timeLogId, DateTime startTime, string? notes = null)
    {
        if (startTime > DateTime.Now.AddMinutes(5))
        {
            throw new ArgumentException("Die Startzeit darf nicht in der Zukunft liegen.", nameof(startTime));
        }

        startTime = TruncateToMinute(startTime);
        DateTime startTimeUtc = ConvertLocalTimeToUtc(startTime);
        ExecuteWithLockRetry(() =>
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            using var command = new SqliteCommand(
                "UPDATE TimeLogs SET StartTime = @startTime, StartTimeUtc = @startTimeUtc, Notes = COALESCE(@notes, Notes) WHERE Id = @id AND EndTime IS NULL",
                connection, transaction);
            command.Parameters.AddWithValue("@id", timeLogId);
            command.Parameters.AddWithValue("@startTime", startTime.ToString("yyyy-MM-dd HH:mm:ss"));
            command.Parameters.AddWithValue("@startTimeUtc", FormatUtcTimestamp(startTimeUtc));
            command.Parameters.AddWithValue("@notes", (object?)notes ?? DBNull.Value);
            if (command.ExecuteNonQuery() != 1)
            {
                throw new InvalidOperationException("Der laufende Zeiteintrag wurde nicht gefunden.");
            }

            transaction.Commit();
        });
        return startTimeUtc;
    }

    public bool StopTimeLog(int timeLogId, DateTime endTime, DateTimeOffset? endInstant = null)
    {
        bool updated = ExecuteWithLockRetry(() =>
        {
            using var connection = OpenConnection();

            using var transaction = connection.BeginTransaction();
            using var selectCommand = new SqliteCommand(
                "SELECT StartTime, StartTimeUtc FROM TimeLogs WHERE Id = @id AND EndTime IS NULL",
                connection,
                transaction);
            selectCommand.Parameters.AddWithValue("@id", timeLogId);
            using SqliteDataReader reader = selectCommand.ExecuteReader();
            if (!reader.Read() ||
                !DateTime.TryParse(reader.GetString(0), CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out DateTime startTime))
            {
                return false;
            }

            DateTime? startTimeUtc = reader.IsDBNull(1) ? null : ParseUtcTimestamp(reader.GetString(1));
            reader.Close();

            DateTime resolvedEndTime = endTime;
            string? endTimeUtc = null;
            if (startTimeUtc is DateTime exactStartTimeUtc)
            {
                DateTimeOffset actualEndInstant = endInstant ?? new DateTimeOffset(resolvedEndTime);
                if (actualEndInstant.UtcDateTime < exactStartTimeUtc)
                {
                    throw new ArgumentException("Die Endzeit darf nicht vor der Startzeit liegen.", nameof(endTime));
                }

                DateTimeOffset normalizedEndInstant = RoundEndTime(
                    new DateTimeOffset(exactStartTimeUtc, TimeSpan.Zero), actualEndInstant);
                resolvedEndTime = normalizedEndInstant.LocalDateTime;
                endTimeUtc = FormatUtcTimestamp(normalizedEndInstant.UtcDateTime);
            }
            else
            {
                if (resolvedEndTime < startTime)
                {
                    throw new ArgumentException("Die Endzeit darf nicht vor der Startzeit liegen.", nameof(endTime));
                }

                resolvedEndTime = RoundEndTime(startTime, resolvedEndTime);
            }

            const string updateQuery = @"
                UPDATE TimeLogs 
                SET EndTime = @endTime, EndTimeUtc = @endTimeUtc
                WHERE Id = @id AND EndTime IS NULL";
            using SqliteCommand command = new SqliteCommand(updateQuery, connection, transaction);
            command.Parameters.AddWithValue("@id", timeLogId);
            command.Parameters.AddWithValue("@endTime", resolvedEndTime.ToString("yyyy-MM-dd HH:mm:ss"));
            command.Parameters.AddWithValue("@endTimeUtc", (object?)endTimeUtc ?? DBNull.Value);
            bool result = command.ExecuteNonQuery() == 1;
            transaction.Commit();
            return result;
        });

        if (updated)
        {
            _hasActiveTimeLog = false;
        }

        return updated;
    }

    // Close this workstation's timers and use the selected employee only for legacy rows without a workstation ID.
    public int CloseOpenTimeLogs(DateTime endTime, DateTimeOffset? endInstant = null)
    {
        int closedCount = CloseOpenTimeLogs(
            _connectionString, endTime, endInstant ?? new DateTimeOffset(endTime),
            GetCurrentEmployeeNumber(), _workstationId);
        if (closedCount > 0)
        {
            _hasActiveTimeLog = false;
        }

        return closedCount;
    }

    private static int CloseOpenTimeLogs(
        string connectionString,
        DateTime endTime,
        DateTimeOffset endInstant,
        string? employeeNumber,
        string workstationId)
    {
        int updatedCount = ExecuteWithLockRetry(() =>
        {
            using var connection = OpenConnection(connectionString);
            using var transaction = connection.BeginTransaction();
            using var selectCommand = new SqliteCommand(
                @"SELECT Id, StartTime, StartTimeUtc FROM TimeLogs
                  WHERE EndTime IS NULL
                    AND (WorkstationId = @workstation OR
                         (WorkstationId IS NULL AND EmployeeNumber = @employee COLLATE NOCASE))",
                connection,
                transaction);
            selectCommand.Parameters.AddWithValue("@workstation", workstationId);
            selectCommand.Parameters.AddWithValue("@employee", (object?)employeeNumber ?? DBNull.Value);
            var openEntries = new List<(int Id, DateTime StartTime, DateTime? StartTimeUtc)>();
            using (var reader = selectCommand.ExecuteReader())
            {
                while (reader.Read())
                {
                    if (DateTime.TryParse(reader.GetString(1), CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out DateTime startTime))
                    {
                        DateTime? startTimeUtc = reader.IsDBNull(2) ? null : ParseUtcTimestamp(reader.GetString(2));
                        openEntries.Add((reader.GetInt32(0), startTime, startTimeUtc));
                    }
                    else
                    {
                        throw new InvalidDataException(
                            $"Open time entry {reader.GetInt32(0)} has an invalid start time.");
                    }
                }
            }

            using var updateCommand = new SqliteCommand(
                "UPDATE TimeLogs SET EndTime = @endTime, EndTimeUtc = @endTimeUtc WHERE Id = @id AND EndTime IS NULL",
                connection,
                transaction);
            var idParameter = updateCommand.Parameters.Add("@id", SqliteType.Integer);
            var endTimeParameter = updateCommand.Parameters.Add("@endTime", SqliteType.Text);
            var endTimeUtcParameter = updateCommand.Parameters.Add("@endTimeUtc", SqliteType.Text);
            int count = 0;
            foreach ((int id, DateTime startTime, DateTime? startTimeUtc) in openEntries)
            {
                idParameter.Value = id;
                DateTime safeEndTime;
                if (startTimeUtc is DateTime exactStartTimeUtc)
                {
                    if (endInstant.UtcDateTime < exactStartTimeUtc)
                    {
                        safeEndTime = startTime;
                        endTimeUtcParameter.Value = FormatUtcTimestamp(exactStartTimeUtc);
                    }
                    else
                    {
                        DateTimeOffset normalizedEndInstant = RoundEndTime(
                            new DateTimeOffset(exactStartTimeUtc, TimeSpan.Zero), endInstant);
                        safeEndTime = normalizedEndInstant.LocalDateTime;
                        endTimeUtcParameter.Value = FormatUtcTimestamp(normalizedEndInstant.UtcDateTime);
                    }
                }
                else
                {
                    safeEndTime = endTime < startTime
                        ? startTime
                        : RoundEndTime(startTime, endTime);
                    endTimeUtcParameter.Value = DBNull.Value;
                }

                endTimeParameter.Value = safeEndTime.ToString("yyyy-MM-dd HH:mm:ss");
                count += updateCommand.ExecuteNonQuery();
            }

            transaction.Commit();
            return count;
        });

        if (updatedCount > 0)
        {
            AppLogger.Warning("timelog.recovered", $"Closed {updatedCount} unfinished time log(s).");
        }

        return updatedCount;
    }

    public void UpdateOpenTimeLogNotes(int timeLogId, string notes)
    {
        ExecuteWithLockRetry(() =>
        {
            using var connection = OpenConnection();
            using var command = new SqliteCommand(
                "UPDATE TimeLogs SET Notes = @notes WHERE Id = @id AND EndTime IS NULL",
                connection);
            command.Parameters.AddWithValue("@id", timeLogId);
            command.Parameters.AddWithValue("@notes", string.IsNullOrWhiteSpace(notes) ? DBNull.Value : notes.Trim());
            if (command.ExecuteNonQuery() != 1)
            {
                throw new InvalidOperationException("Der laufende Zeiteintrag wurde nicht gefunden.");
            }
        });
    }

    public void UpdateTimeLogBilled(int timeLogId, bool isBilled)
    {
        ExecuteWithLockRetry(() =>
        {
            using var connection = OpenConnection();
            using var command = new SqliteCommand(
                "UPDATE TimeLogs SET IsBilled = @isBilled WHERE Id = @id",
                connection);
            command.Parameters.AddWithValue("@id", timeLogId);
            command.Parameters.AddWithValue("@isBilled", isBilled ? 1 : 0);
            if (command.ExecuteNonQuery() != 1)
            {
                throw new InvalidOperationException($"Time log {timeLogId} was not found.");
            }
        });
    }

    public void MarkTimeLogsBilled(IEnumerable<int> timeLogIds)
    {
        UpdateTimeLogsBilled(timeLogIds, true);
    }

    public void UpdateTimeLogsBilled(IEnumerable<int> timeLogIds, bool isBilled)
    {
        ArgumentNullException.ThrowIfNull(timeLogIds);
        int[] ids = timeLogIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return;
        }

        ExecuteWithLockRetry(() =>
        {
            using var connection = OpenConnection();
            using SqliteTransaction transaction = connection.BeginTransaction();
            using var command = new SqliteCommand(
                "UPDATE TimeLogs SET IsBilled = @isBilled WHERE Id = @id",
                connection,
                transaction);
            command.Parameters.AddWithValue("@isBilled", isBilled ? 1 : 0);
            SqliteParameter idParameter = command.Parameters.Add("@id", SqliteType.Integer);

            foreach (int id in ids)
            {
                idParameter.Value = id;
                if (command.ExecuteNonQuery() != 1)
                {
                    throw new InvalidOperationException($"Time log {id} was not found.");
                }
            }

            transaction.Commit();
        });
    }

    public void UpdateTimeLog(int timeLogId, string clientNumber, DateTime startTime, DateTime endTime, string? notes = null)
    {
        if (string.IsNullOrWhiteSpace(clientNumber))
        {
            throw new ArgumentException("Die Kundennummer darf nicht leer sein.", nameof(clientNumber));
        }

        if (startTime > DateTime.Now.AddMinutes(5) || endTime > DateTime.Now.AddMinutes(5))
        {
            throw new ArgumentException("Ein abgeschlossener Zeiteintrag darf nicht in der Zukunft liegen.");
        }

        startTime = TruncateToMinute(startTime);
        DateTime startTimeUtc = ConvertLocalTimeToUtc(startTime);
        DateTime endTimeUtc = ConvertLocalTimeToUtc(endTime);
        if (endTimeUtc < startTimeUtc)
        {
            throw new ArgumentException("Die Endzeit darf nicht vor der Startzeit liegen.", nameof(endTime));
        }

        DateTimeOffset normalizedEndInstant = RoundEndTime(
            new DateTimeOffset(startTimeUtc, TimeSpan.Zero),
            new DateTimeOffset(endTimeUtc, TimeSpan.Zero));
        endTimeUtc = normalizedEndInstant.UtcDateTime;
        endTime = normalizedEndInstant.LocalDateTime;
        ExecuteWithLockRetry(() =>
        {
            using var connection = OpenConnection();
            using var command = new SqliteCommand(
                @"UPDATE TimeLogs
                  SET ClientNumber = @clientNumber, StartTime = @startTime, EndTime = @endTime,
                      StartTimeUtc = @startTimeUtc, EndTimeUtc = @endTimeUtc, Notes = @notes
                  WHERE Id = @id AND EndTime IS NOT NULL",
                connection);
            command.Parameters.AddWithValue("@id", timeLogId);
            command.Parameters.AddWithValue("@clientNumber", clientNumber.Trim());
            command.Parameters.AddWithValue("@startTime", startTime.ToString("yyyy-MM-dd HH:mm:ss"));
            command.Parameters.AddWithValue("@endTime", endTime.ToString("yyyy-MM-dd HH:mm:ss"));
            command.Parameters.AddWithValue("@startTimeUtc", FormatUtcTimestamp(startTimeUtc));
            command.Parameters.AddWithValue("@endTimeUtc", FormatUtcTimestamp(endTimeUtc));
            command.Parameters.AddWithValue("@notes", (object?)notes ?? DBNull.Value);
            if (command.ExecuteNonQuery() != 1)
            {
                throw new InvalidOperationException("Der Eintrag wurde nicht gefunden oder die Zeiterfassung läuft noch.");
            }
        });
    }

    public void DeleteTimeLog(int timeLogId)
    {
        ExecuteWithLockRetry(() =>
        {
            using var connection = OpenConnection();
            using var command = new SqliteCommand(
                "DELETE FROM TimeLogs WHERE Id = @id AND EndTime IS NOT NULL",
                connection);
            command.Parameters.AddWithValue("@id", timeLogId);
            if (command.ExecuteNonQuery() != 1)
            {
                throw new InvalidOperationException("Der Eintrag wurde nicht gefunden oder die Zeiterfassung läuft noch.");
            }
        });
    }

    public void DeleteTimeLogs(IReadOnlyCollection<int> timeLogIds)
    {
        int[] distinctIds = timeLogIds.Distinct().ToArray();
        if (distinctIds.Length == 0)
        {
            throw new ArgumentException("Es wurden keine Zeiteinträge zum Löschen ausgewählt.", nameof(timeLogIds));
        }

        ExecuteWithLockRetry(() =>
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            using var command = new SqliteCommand(
                "DELETE FROM TimeLogs WHERE Id = @id AND EndTime IS NOT NULL",
                connection,
                transaction);
            var idParameter = command.Parameters.Add("@id", SqliteType.Integer);

            foreach (int id in distinctIds)
            {
                idParameter.Value = id;
                if (command.ExecuteNonQuery() != 1)
                {
                    throw new InvalidOperationException(
                        "Mindestens ein ausgewählter Zeiteintrag wurde nicht gefunden oder die Zeiterfassung läuft noch. Es wurden keine Einträge gelöscht.");
                }
            }

            transaction.Commit();
        });
    }

    // Method to retrieve all time logs for a specific client
    public List<TimeLog> GetTimeLogs(string clientNumber)
    {
        var timeLogs = new List<TimeLog>();

        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        const string selectQuery = "SELECT Id, ClientNumber, StartTime, EndTime, IsBilled, Notes, EmployeeNumber, StartTimeUtc, EndTimeUtc FROM TimeLogs WHERE ClientNumber = @clientNumber";
        using SqliteCommand command = new SqliteCommand(selectQuery, connection);
        command.Parameters.AddWithValue("@clientNumber", clientNumber);
        using SqliteDataReader reader = command.ExecuteReader();

        while (reader.Read())
        {
            timeLogs.Add(ReadTimeLog(reader));
        }

        return timeLogs;
    }

    // Method to retrieve all time logs
    public List<TimeLog> GetAllTimeLogs()
    {
        var timeLogs = new List<TimeLog>();

        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        const string selectQuery = "SELECT Id, ClientNumber, StartTime, EndTime, IsBilled, Notes, EmployeeNumber, StartTimeUtc, EndTimeUtc FROM TimeLogs ORDER BY StartTime DESC";
        using SqliteCommand command = new SqliteCommand(selectQuery, connection);
        using SqliteDataReader reader = command.ExecuteReader();

        while (reader.Read())
        {
            timeLogs.Add(ReadTimeLog(reader));
        }

        return timeLogs;
    }

    private static TimeLog ReadTimeLog(SqliteDataReader reader)
    {
        return new TimeLog
        {
            Id = reader.GetInt32(0),
            ClientNumber = reader.GetString(1),
            StartTime = reader.IsDBNull(2)
                ? null
                : DateTime.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
            EndTime = reader.IsDBNull(3)
                ? null
                : DateTime.Parse(reader.GetString(3), CultureInfo.InvariantCulture),
            IsBilled = reader.GetInt32(4) != 0,
            Notes = reader.IsDBNull(5) ? null : reader.GetString(5),
            EmployeeNumber = reader.IsDBNull(6) ? null : reader.GetString(6),
            StartTimeUtc = reader.IsDBNull(7) ? null : ParseUtcTimestamp(reader.GetString(7)),
            EndTimeUtc = reader.IsDBNull(8) ? null : ParseUtcTimestamp(reader.GetString(8))
        };
    }

    private static string RequireEmployeeNumber(SqliteConnection connection, string? employeeNumber)
    {
        if (string.IsNullOrWhiteSpace(employeeNumber))
        {
            throw new InvalidOperationException(
                "Bitte legen Sie im Mitarbeiter-Tab einen aktuellen Mitarbeiter fest, bevor Sie Zeiteinträge erfassen.");
        }

        string normalizedNumber = employeeNumber.Trim();
        using var command = new SqliteCommand(
            "SELECT EXISTS(SELECT 1 FROM Employees WHERE EmployeeNumber = @number COLLATE NOCASE)",
            connection);
        command.Parameters.AddWithValue("@number", normalizedNumber);
        if (Convert.ToInt32(command.ExecuteScalar()) == 0)
        {
            throw new InvalidOperationException(
                "Der aktuelle Mitarbeiter wurde nicht gefunden. Bitte wählen Sie ihn im Mitarbeiter-Tab erneut aus.");
        }

        return normalizedNumber;
    }

    private static Customer ReadCustomer(SqliteDataReader reader)
    {
        return new Customer
        {
            ClientNumber = reader.GetString(0),
            FirstName = reader.GetString(1),
            LastName = reader.GetString(2),
            Company = reader.GetString(3),
            Street = reader.GetString(4),
            PostalCode = reader.GetString(5),
            City = reader.GetString(6),
            PhoneNumber = reader.GetString(7),
            HourlyRate = reader.IsDBNull(8) ? null : reader.GetDecimal(8)
        };
    }

    public List<Employee> GetAllEmployees()
    {
        var employees = new List<Employee>();
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = new SqliteCommand(
            "SELECT EmployeeNumber, FirstName, LastName FROM Employees ORDER BY EmployeeNumber COLLATE NOCASE",
            connection);
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            employees.Add(new Employee
            {
                EmployeeNumber = reader.GetString(0),
                FirstName = reader.GetString(1),
                LastName = reader.GetString(2)
            });
        }

        return employees;
    }

    public Employee? GetEmployee(string employeeNumber)
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = new SqliteCommand(
            "SELECT EmployeeNumber, FirstName, LastName FROM Employees WHERE EmployeeNumber = @number COLLATE NOCASE",
            connection);
        command.Parameters.AddWithValue("@number", employeeNumber.Trim());
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read()
            ? new Employee
            {
                EmployeeNumber = reader.GetString(0),
                FirstName = reader.GetString(1),
                LastName = reader.GetString(2)
            }
            : null;
    }

    // The selected employee is stored per PC (not in the shared database) so several
    // workstations can use one database with different employees.
    public string? GetCurrentEmployeeNumber()
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return GetCurrentEmployeeNumber(connection);
    }

    private string? GetCurrentEmployeeNumber(SqliteConnection connection)
    {
        string? number;
        if (File.Exists(_currentEmployeePath))
        {
            number = File.ReadAllText(_currentEmployeePath).Trim();
        }
        else
        {
            // Databases from earlier versions stored the selection inside the database.
            using var legacyCommand = new SqliteCommand(
                "SELECT SettingValue FROM AppSettings WHERE SettingKey = 'CurrentEmployeeNumber'",
                connection);
            number = (legacyCommand.ExecuteScalar() as string)?.Trim();
        }

        if (string.IsNullOrEmpty(number))
        {
            return null;
        }

        using var command = new SqliteCommand(
            "SELECT EmployeeNumber FROM Employees WHERE EmployeeNumber = @number COLLATE NOCASE",
            connection);
        command.Parameters.AddWithValue("@number", number);
        return command.ExecuteScalar() as string;
    }

    private void WriteCurrentEmployeeNumber(string? employeeNumber)
    {
        string? directory = Path.GetDirectoryName(_currentEmployeePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(_currentEmployeePath, employeeNumber?.Trim() ?? string.Empty);
    }

    public void SetCurrentEmployeeNumber(string? employeeNumber)
    {
        if (string.IsNullOrWhiteSpace(employeeNumber))
        {
            WriteCurrentEmployeeNumber(null);
            return;
        }

        string normalizedNumber = employeeNumber.Trim();
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var existsCommand = new SqliteCommand(
            "SELECT EXISTS(SELECT 1 FROM Employees WHERE EmployeeNumber = @number COLLATE NOCASE)",
            connection);
        existsCommand.Parameters.AddWithValue("@number", normalizedNumber);
        if (Convert.ToInt32(existsCommand.ExecuteScalar()) == 0)
        {
            throw new InvalidOperationException("Der ausgewählte Mitarbeiter wurde nicht gefunden.");
        }

        WriteCurrentEmployeeNumber(normalizedNumber);
    }

    public int GetTimeLogCountForEmployee(string employeeNumber)
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = new SqliteCommand(
            "SELECT COUNT(*) FROM TimeLogs WHERE EmployeeNumber = @number COLLATE NOCASE",
            connection);
        command.Parameters.AddWithValue("@number", employeeNumber.Trim());
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public void SaveEmployee(Employee employee, string? originalEmployeeNumber = null, bool makeCurrent = false)
    {
        if (string.IsNullOrWhiteSpace(employee.EmployeeNumber))
        {
            throw new ArgumentException("Die Mitarbeiternummer darf nicht leer sein.", nameof(employee));
        }

        string number = employee.EmployeeNumber.Trim();
        string? renamedFrom = ExecuteWithLockRetry(() =>
        {
            string? renamed = null;
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();

            if (!string.IsNullOrWhiteSpace(originalEmployeeNumber))
            {
                using var updateEmployee = new SqliteCommand(
                    @"UPDATE Employees SET EmployeeNumber = @number, FirstName = @firstName, LastName = @lastName
                      WHERE EmployeeNumber = @original COLLATE NOCASE",
                    connection, transaction);
                AddEmployeeParameters(updateEmployee, employee, number);
                updateEmployee.Parameters.AddWithValue("@original", originalEmployeeNumber.Trim());
                if (updateEmployee.ExecuteNonQuery() != 1)
                {
                    throw new InvalidOperationException("Der Mitarbeiter wurde nicht gefunden.");
                }

                using var updateLogs = new SqliteCommand(
                    "UPDATE TimeLogs SET EmployeeNumber = @number WHERE EmployeeNumber = @original COLLATE NOCASE",
                    connection, transaction);
                updateLogs.Parameters.AddWithValue("@number", number);
                updateLogs.Parameters.AddWithValue("@original", originalEmployeeNumber.Trim());
                updateLogs.ExecuteNonQuery();

                renamed = originalEmployeeNumber.Trim();
            }
            else
            {
                using var insertEmployee = new SqliteCommand(
                    "INSERT INTO Employees (EmployeeNumber, FirstName, LastName) VALUES (@number, @firstName, @lastName)",
                    connection, transaction);
                AddEmployeeParameters(insertEmployee, employee, number);
                insertEmployee.ExecuteNonQuery();
            }

            transaction.Commit();
            return renamed;
        });

        if (makeCurrent ||
            (renamedFrom is not null &&
             string.Equals(GetStoredEmployeeNumber(), renamedFrom, StringComparison.OrdinalIgnoreCase)))
        {
            WriteCurrentEmployeeNumber(number);
        }
    }

    private string? GetStoredEmployeeNumber()
    {
        return File.Exists(_currentEmployeePath) ? File.ReadAllText(_currentEmployeePath).Trim() : null;
    }

    public void DeleteEmployee(string employeeNumber)
    {
        ExecuteWithLockRetry(() =>
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();

            using var countCommand = new SqliteCommand(
                "SELECT COUNT(*) FROM TimeLogs WHERE EmployeeNumber = @number COLLATE NOCASE",
                connection, transaction);
            countCommand.Parameters.AddWithValue("@number", employeeNumber.Trim());
            int timeLogCount = Convert.ToInt32(countCommand.ExecuteScalar());
            if (timeLogCount > 0)
            {
                string entryLabel = timeLogCount == 1 ? "Zeiteintrag" : "Zeiteinträge";
                throw new InvalidOperationException(
                    $"Der Mitarbeiter kann nicht gelöscht werden, da ihm {timeLogCount} {entryLabel} zugeordnet sind.");
            }

            using var deleteCommand = new SqliteCommand(
                "DELETE FROM Employees WHERE EmployeeNumber = @number COLLATE NOCASE",
                connection, transaction);
            deleteCommand.Parameters.AddWithValue("@number", employeeNumber.Trim());
            if (deleteCommand.ExecuteNonQuery() != 1)
            {
                throw new InvalidOperationException("Der Mitarbeiter wurde nicht gefunden.");
            }

            transaction.Commit();
        });

        if (string.Equals(GetStoredEmployeeNumber(), employeeNumber.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            WriteCurrentEmployeeNumber(null);
        }
    }

    private static void AddEmployeeParameters(SqliteCommand command, Employee employee, string employeeNumber)
    {
        command.Parameters.AddWithValue("@number", employeeNumber);
        command.Parameters.AddWithValue("@firstName", employee.FirstName.Trim());
        command.Parameters.AddWithValue("@lastName", employee.LastName.Trim());
    }

    private static void AddCustomerParameters(SqliteCommand command, Customer customer)
    {
        command.Parameters.AddWithValue("@number", customer.ClientNumber.Trim());
        command.Parameters.AddWithValue("@firstName", customer.FirstName.Trim());
        command.Parameters.AddWithValue("@lastName", customer.LastName.Trim());
        command.Parameters.AddWithValue("@company", customer.Company.Trim());
        command.Parameters.AddWithValue("@street", customer.Street.Trim());
        command.Parameters.AddWithValue("@postalCode", customer.PostalCode.Trim());
        command.Parameters.AddWithValue("@city", customer.City.Trim());
        command.Parameters.AddWithValue("@phone", customer.PhoneNumber.Trim());
        command.Parameters.AddWithValue("@hourlyRate", customer.HourlyRate.HasValue
            ? customer.HourlyRate.Value
            : DBNull.Value);
    }

    private int GetCount(string tableName)
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = new SqliteCommand($"SELECT COUNT(*) FROM {tableName}", connection);
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private void EnsureCanSwitchDatabase()
    {
        if (_hasActiveTimeLog)
        {
            throw new InvalidOperationException(
                "Bitte stoppen Sie zuerst die laufende Zeiterfassung, bevor Sie die Datenbank wechseln.");
        }
    }

    private static bool IsTransientLockError(SqliteException ex) => ex.SqliteErrorCode is 5 or 6;

    /// <summary>
    /// Retries short-lived SQLite busy/locked contention without masking real database errors.
    /// </summary>
    internal static T ExecuteWithLockRetry<T>(Func<T> operation, int maxAttempts = 4, int initialDelayMs = 50)
    {
        int delayMs = initialDelayMs;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return operation();
            }
            catch (SqliteException ex) when (attempt < maxAttempts && IsTransientLockError(ex))
            {
                Thread.Sleep(delayMs);
                delayMs *= 2;
            }
        }
    }

    internal static void ExecuteWithLockRetry(Action operation, int maxAttempts = 4, int initialDelayMs = 50)
    {
        ExecuteWithLockRetry(() =>
        {
            operation();
            return true;
        }, maxAttempts, initialDelayMs);
    }

    private SqliteConnection OpenConnection() => OpenConnection(_connectionString);

    private static SqliteConnection OpenConnection(string connectionString)
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var busyCommand = new SqliteCommand("PRAGMA busy_timeout = 5000;", connection);
        busyCommand.ExecuteNonQuery();
        return connection;
    }

    private static string BuildConnectionString(string path, SqliteOpenMode mode, bool pooling = true)
    {
        return new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = pooling,
            DefaultTimeout = 5
        }.ToString();
    }

    private static string RunIntegrityCheck(SqliteConnection connection)
    {
        using var command = new SqliteCommand("PRAGMA integrity_check", connection);
        using var reader = command.ExecuteReader();
        List<string> results = [];
        while (reader.Read())
        {
            results.Add(reader.GetString(0));
        }

        return results.Count == 0
            ? "Integritätsprüfung lieferte kein Ergebnis."
            : string.Join(Environment.NewLine, results);
    }

    private static void EnsureDatabaseIntegrity(SqliteConnection connection)
    {
        string result = RunIntegrityCheck(connection);
        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Die Datenbankprüfung ist fehlgeschlagen: {result}");
        }
    }

    private static string GetDatabaseConfigurationPath()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kronix",
            "database-path.txt");
    }

    private static string GetOrCreateWorkstationId(string settingsDirectory)
    {
        Directory.CreateDirectory(settingsDirectory);
        string path = Path.Combine(settingsDirectory, "workstation-id.txt");
        if (File.Exists(path))
        {
            return ReadWorkstationId(path);
        }

        string workstationId = Guid.NewGuid().ToString("N");
        string temporaryPath = Path.Combine(settingsDirectory, $"workstation-id.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporaryPath, workstationId);
            try
            {
                File.Move(temporaryPath, path);
                return workstationId;
            }
            catch (IOException) when (File.Exists(path))
            {
                return ReadWorkstationId(path);
            }
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static string ReadWorkstationId(string path)
    {
        string value = File.ReadAllText(path).Trim();
        return Guid.TryParseExact(value, "N", out Guid workstationId)
            ? workstationId.ToString("N")
            : throw new InvalidDataException("Die lokale Arbeitsplatz-ID ist ungültig.");
    }

    private static string? GetConfiguredDatabasePath(string configPath)
    {
        try
        {
            return File.Exists(configPath) ? File.ReadAllText(configPath).Trim() : null;
        }
        catch (Exception ex)
        {
            AppLogger.Error("database.config_read_failed", "Could not read the saved database location.", ex);
            throw;
        }
    }

    private void SaveConfiguredDatabasePath(string path)
    {
        string? directory = Path.GetDirectoryName(_databasePathSettingPath);
        if (string.IsNullOrEmpty(directory))
        {
            throw new InvalidOperationException("Der Speicherort der Datenbankeinstellung ist ungültig.");
        }

        Directory.CreateDirectory(directory);
        string temporaryPath = Path.Combine(directory, $"{Path.GetFileName(_databasePathSettingPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporaryPath, path);
            File.Move(temporaryPath, _databasePathSettingPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }

            throw;
        }
    }

    private static DateTime TruncateToMinute(DateTime value)
    {
        return new DateTime(value.Year, value.Month, value.Day, value.Hour, value.Minute, 0, value.Kind);
    }

    private static DateTime RoundEndTime(DateTime startTime, DateTime actualEndTime)
    {
        TimeSpan elapsed = actualEndTime - startTime;
        int roundedIntervals = Math.Max(1, (int)Math.Ceiling(elapsed.TotalMinutes / 5));
        return startTime.AddMinutes(roundedIntervals * 5);
    }

    private static DateTimeOffset RoundEndTime(DateTimeOffset startTime, DateTimeOffset actualEndTime)
    {
        TimeSpan elapsed = actualEndTime - startTime;
        int roundedIntervals = Math.Max(1, (int)Math.Ceiling(elapsed.TotalMinutes / 5));
        return startTime.AddMinutes(roundedIntervals * 5);
    }

    private static DateTime ConvertLocalTimeToUtc(DateTime localTime)
    {
        if (localTime.Kind == DateTimeKind.Utc)
        {
            return localTime;
        }

        if (localTime.Kind == DateTimeKind.Local)
        {
            return localTime.ToUniversalTime();
        }

        DateTime unspecifiedTime = DateTime.SpecifyKind(localTime, DateTimeKind.Unspecified);
        TimeZoneInfo localTimeZone = TimeZoneInfo.Local;
        if (localTimeZone.IsInvalidTime(unspecifiedTime))
        {
            throw new ArgumentException(
                "Diese Ortszeit existiert wegen der Sommerzeitumstellung nicht.", nameof(localTime));
        }

        if (localTimeZone.IsAmbiguousTime(unspecifiedTime))
        {
            TimeSpan[] offsets = localTimeZone.GetAmbiguousTimeOffsets(unspecifiedTime);
            TimeSpan offset = offsets.Length > 0 ? offsets[0] : localTimeZone.GetUtcOffset(unspecifiedTime);
            return new DateTimeOffset(unspecifiedTime, offset).UtcDateTime;
        }

        return TimeZoneInfo.ConvertTimeToUtc(unspecifiedTime, localTimeZone);
    }

    private static string FormatUtcTimestamp(DateTime utcTime)
    {
        return DateTime.SpecifyKind(utcTime, DateTimeKind.Utc)
            .ToString("O", CultureInfo.InvariantCulture);
    }

    private static DateTime ParseUtcTimestamp(string value)
    {
        return DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
    }
}
