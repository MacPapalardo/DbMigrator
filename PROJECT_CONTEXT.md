Мы разрабатываем кроссплатформенное приложение **DbMigrator** на **C# (.NET 8)** для двусторонней миграции тяжелых баз данных (**MS SQL Server ⇄ PostgreSQL**).

### 1. Структура решения (`DbMigrator.sln`):
1. **`DbMigrator.Core` (Class Library, `net8.0`)**:
   - **NuGet-пакеты:** `Microsoft.Data.SqlClient` (5.2.2), `Npgsql` (8.x/9.x), `Microsoft.SqlServer.TransactSql.ScriptDom`.
   - **`Abstractions/IDatabaseProviders.cs`**: базовые интерфейсы провайдеров (`ISchemaReader`, `IDdlGenerator`, `IDataBulkTransfer`, `IProgrammabilityTranslator`).
   - **`Models/`**:
     - `DatabaseSchema.cs` — модели `DatabaseSchema`, `TableMetadata`, `ColumnMetadata` (включая `IsIdentity`, `IdentitySeed`, `IdentityIncrement`, `IsComputed`, `ComputedDefinition`), `IndexMetadata`, `ForeignKeyMetadata`, `ProgrammableObject` (`ResultColumns`).
     - `ConnectionSettings.cs` — параметры подключения + ручная строка подключения (`UseRawConnectionString`). Enum `DatabaseEngineType` (`MsSql`, `PostgreSql`, `Oracle`, `MySql`).
     - `MigrationOptions.cs` — `SchemaOnly` («Только структура»), `ConvertIdentifiersToSnakeCase` (`snake_case` / `PascalCase`), `DropTablesIfExists`, `MaxParallelTables`, `TargetSchemaOverride`.
     - `MigrationProgress.cs` — модель прогресса по фазам и таблицам.
   - **`Services/`**:
     - `MigrationProviderFactory.cs` — фабрика пайплайнов (`MigrationPipeline`) для выбранной пары СУБД (`MsSql ➔ PostgreSql` и `PostgreSql ➔ MsSql`).
     - `MigrationEngine.cs` — 4-фазный оркестратор миграции:
       1. Фаза 1: Pre-Data DDL (схемы, таблицы, `IDENTITY`, вычисляемые колонки, `PRIMARY KEY`).
       2. Фаза 2: Параллельная потоковая заливка данных (`SemaphoreSlim`) через бинарный `COPY` (`PostgresBulkDataTransfer`) или `SqlBulkCopy` (`MsSqlBulkDataTransfer`). Пропускается при `SchemaOnly = true`.
       3. Фаза 3: Post-Data DDL (вторичные индексы, `FOREIGN KEY`) и синхронизация автоинкрементов (`setval` в PG / `DBCC CHECKIDENT` в MS SQL).
       4. Фаза 4: Безопасная авто-накатка программных объектов в порядке `FUNCTION` ➔ `VIEW` ➔ остальные. Упавшие или неподдерживаемые объекты сохраняются в `manual_review_objects.sql`.
     - **`Services/MsSql/`**: `MsSqlSchemaReader.cs` (с `dm_exec_describe_first_result_set_for_object`), `MsSqlTypeMapper.cs`, `MsSqlDdlGenerator.cs`, `MsSqlBulkDataTransfer.cs` (`SqlBulkCopy` + `PostgresToMsSqlDataReader`).
     - **`Services/Postgres/`**: `PostgresSchemaReader.cs`, `PostgresTypeMapper.cs`, `PostgresDdlGenerator.cs`, `PostgresBulkDataTransfer.cs` (`NpgsqlBinaryImporter`).
     - `ProgrammabilityConverter.cs` — AST-транслятор **T-SQL ➔ PL/pgSQL** (`TSql160Parser` / `ScriptDom`): `VIEW`, `TRIGGER` (включая `UPDATE ... FROM ... JOIN inserted` ➔ `BEFORE` с `NEW.`), `PROCEDURE` (`SELECT`-процедуры ➔ `FUNCTION ... RETURNS TABLE` с `#variable_conflict use_column` и `FirstSelectColumnsFinder`), скалярные/табличные `FUNCTION` (`QueryParenthesisExpression`), `IF/ELSIF/ELSE`, `CASE`, `WHILE`, `TRY...CATCH`, `#temp`, `CROSS/OUTER APPLY` ➔ `LATERAL`, `IIF`, `CONVERT`, `CHARINDEX`, `DATEADD`, `TOP N`.
     - `PlPgSqlToTSqlTranslator.cs` — обратный транслятор **PL/pgSQL ➔ T-SQL**: `VIEW` (`LATERAL` ➔ `APPLY`, `STRPOS` ➔ `CHARINDEX`, `LIMIT` ➔ `TOP`), скалярные и inline табличные `FUNCTION`, многострочные `RETURNS TABLE` ➔ `PROCEDURE`, `TRIGGER` (`BEFORE` с `NEW.` ➔ `AFTER` с `UPDATE ... JOIN inserted`), `IF/ELSEIF/ELSE`, `CASE`, `WHILE`, `EXCEPTION` ➔ `TRY...CATCH`, `CREATE TEMP TABLE` ➔ `#Temp`.

2. **`DbMigrator.Desktop` (Avalonia UI `11.2.3`, `net8.0`, Windows/Linux)**:
   - Кастомная рамка окна без стандартного заголовка Windows (`MainWindow.axaml`), MVVM (`CommunityToolkit.Mvvm`).
   - 5-шаговый Мастер на отдельных `UserControl` (`Views/Steps/` + `ViewModels/Steps/` + `MigrationSession.cs` с автосохранением профилей в `connection_profiles.json`):
     - Шаг 1: Подключения (поля или строка подключения) + кнопка обмена местами (`⇄`).
     - Шаг 2: Статистика и обзор структуры исходной БД.
     - Шаг 3: Выбор таблиц, фильтр, «Только структура», `snake_case`/`PascalCase`, потоки, предпросмотр DDL.
     - Шаг 4: Выбор программных объектов (автопереносимые активны, ручные заблокированы серым).
     - Шаг 5: Сводка, запуск с прогресс-баром, журнал, открытие папки с `.sql` отчётом и кнопка «Завершить».

3. **`DbMigrator.Cli` (Console App, `net8.0` + `Spectre.Console`)**:
   - Автономный консольный раннер (`CliMigrationConfig.cs` + `Program.cs`): генерация шаблона `--init`, запуск по конфигу `--config migration.json`, фильтрация `IncludeTables` / `ExcludeTables`, прогресс-бар и выгрузка отчёта.

### 2. Текущий статус и следующие задачи:
- Ядро `MS SQL ⇄ PostgreSQL`, десктопный Мастер и консольный раннер `DbMigrator.Cli` полностью реализованы и протестированы.
- **Следующие задачи:**
  1. Редизайн UI `DbMigrator.Desktop` в современном стиле (светлая/тёмная тема, карточки, акцентные цвета, чистая типографика).
  2. Настройка публикации автономных single-file сборок (`dotnet publish`) под **Windows x64** и **Linux x64**.
  
--------------------------------------------------------------------
Мы разрабатываем кроссплатформенное приложение **DbMigrator** на **C# (.NET 8)** для миграции тяжелых баз данных между **MS SQL Server**, **PostgreSQL** и **MySQL** (с заделом под **Oracle**).

### 1. Структура решения (`DbMigrator.sln`):
1. **`DbMigrator.Core` (Class Library, `net8.0`)**:
   - **NuGet-пакеты:** `Microsoft.Data.SqlClient` (5.2.2), `Npgsql` (8.x/9.x), `MySqlConnector` (2.6.1), `Microsoft.SqlServer.TransactSql.ScriptDom`.
   - **`Abstractions/IDatabaseProviders.cs`**: единые интерфейсы провайдеров (`ISchemaReader`, `IDdlGenerator`, `IDataBulkTransfer`, `IProgrammabilityTranslator`).
   - **`Models/`**:
     - `DatabaseSchema.cs` — метаданные (`TableMetadata`, `ColumnMetadata` с `IsIdentity` и `IsComputed`, `IndexMetadata`, `ForeignKeyMetadata`, `ProgrammableObject` с `ResultColumns`).
     - `ConnectionSettings.cs` — параметры подключения и генерация строк для `MsSql`, `PostgreSql`, `MySql`, `Oracle` + ручная строка (`UseRawConnectionString`).
     - `MigrationOptions.cs` — `SchemaOnly` («Только структура»), `ConvertIdentifiersToSnakeCase` (`snake_case` / `PascalCase`), `DropTablesIfExists`, `MaxParallelTables`, `TargetSchemaOverride`.
     - `MigrationProgress.cs` — прогресс по фазам и таблицам.
   - **`Services/`**:
     - `MigrationProviderFactory.cs` — фабрика пайплайнов для поддерживаемых пар (`MsSql ⇄ PostgreSql`, `MsSql ⇄ MySql`).
     - `MigrationEngine.cs` — 4-фазный оркестратор: 1) Pre-Data DDL, 2) параллельная потоковая заливка данных (`SemaphoreSlim`), 3) Post-Data DDL + синхронизация автоинкрементов, 4) безопасная авто-накатка программных объектов (`FUNCTION` ➔ `VIEW` ➔ остальные) и сохранение неперенесенных объектов в `manual_review_objects.sql`.
     - **`Services/MsSql/`**: `MsSqlSchemaReader.cs`, `MsSqlTypeMapper.cs`, `MsSqlDdlGenerator.cs`, `MsSqlBulkDataTransfer.cs` (`SqlBulkCopy` + адаптер `SourceToMsSqlDataReader` для `Npgsql` и `MySqlConnector`), `PlPgSqlToTSqlTranslator.cs`, `MySqlToTSqlTranslator.cs`.
     - **`Services/Postgres/`**: `PostgresSchemaReader.cs`, `PostgresTypeMapper.cs`, `PostgresDdlGenerator.cs`, `PostgresBulkDataTransfer.cs` (`NpgsqlBinaryImporter`), `ProgrammabilityConverter.cs` (или `TSqlToPostgresTranslator.cs` — AST-транслятор T-SQL ➔ PL/pgSQL на базе `ScriptDom`).
     - **`Services/MySql/`**: `MySqlSchemaReader.cs`, `MySqlTypeMapper.cs`, `MySqlDdlGenerator.cs` (коллизии имён таблиц, лимиты ключей `utf8mb4`), `MySqlBulkDataTransfer.cs` (`MySqlBulkCopy` + авто-фолбэк на пакетный Multi-Row `INSERT`), `TSqlToMySqlTranslator.cs` (AST-транслятор T-SQL ➔ MySQL на базе `ScriptDom`).

2. **`DbMigrator.Desktop` (Avalonia UI `11.2.3`, `net8.0`, Windows/Linux)**:
   - Кастомная рамка окна, тёмная тема (`Styles/AppTheme.axaml`, фон `#131314`, карточки `#1E1F20`, акцент `#A8C7FA`), плавные переходы полей ввода без мерцания.
   - 5-шаговый Мастер (`Views/Steps/` + `ViewModels/Steps/` + `MigrationSession.cs` с `connection_profiles.json` и кнопкой обмена `⇄`).

3. **`DbMigrator.Cli` (Console App, `net8.0` + `Spectre.Console`)**:
   - Автономный раннер (`CliMigrationConfig.cs` + `Program.cs`, спиннер `Spinner.Known.Ascii`, UTF-8): `--init` и `--config migration.json`.

### 2. Текущий статус и следующая задача:
- Реализованы и протестированы 4 направления: **`MS SQL ⇄ PostgreSQL`** и **`MS SQL ⇄ MySQL`**.
- **Следующая задача:** реализовать связку **`PostgreSQL ➔ MySQL`** (адаптировать `MySqlTypeMapper` и `MySqlDdlGenerator` под типы и выражения Postgres, добавить чтение из Postgres в `MySqlBulkDataTransfer`, написать `PlPgSqlToMySqlTranslator` и зарегистрировать пару в `MigrationProviderFactory`).

--------------------------------------------------------------------
Мы разрабатываем кроссплатформенное приложение **DbMigrator** на **C# (.NET 8)** для миграции тяжелых баз данных между **MS SQL Server**, **PostgreSQL** и **MySQL** (с архитектурным заделом под **Oracle**).

### 1. Структура решения (`DbMigrator.sln`):
1. **`DbMigrator.Core` (Class Library, `net8.0`)**:
   - **NuGet-пакеты:** `Microsoft.Data.SqlClient` (5.2.2), `Npgsql` (8.x/9.x), `MySqlConnector` (2.6.1), `Microsoft.SqlServer.TransactSql.ScriptDom`.
   - **`Abstractions/IDatabaseProviders.cs`**: единые интерфейсы провайдеров (`ISchemaReader`, `IDdlGenerator`, `IDataBulkTransfer`, `IProgrammabilityTranslator`).
   - **`Models/`**:
     - `DatabaseSchema.cs` — метаданные (`TableMetadata`, `ColumnMetadata` с `IsIdentity` и `IsComputed`, `IndexMetadata`, `ForeignKeyMetadata`, `ProgrammableObject` с `ResultColumns`).
     - `ConnectionSettings.cs` — параметры подключения и генерация строк для `MsSql`, `PostgreSql`, `MySql`, `Oracle` + ручная строка (`UseRawConnectionString`).
     - `MigrationOptions.cs` — `SchemaOnly` («Только структура»), `ConvertIdentifiersToSnakeCase` (`snake_case` / `PascalCase`), `DropTablesIfExists`, `MaxParallelTables`, `TargetSchemaOverride`.
     - `MigrationProgress.cs` — прогресс по фазам и таблицам.
   - **`Services/`**:
     - `MigrationProviderFactory.cs` — фабрика пайплайнов для всех 6 пар (`MsSql ⇄ PostgreSql`, `MsSql ⇄ MySql`, `PostgreSql ⇄ MySql`).
     - `MigrationEngine.cs` — 4-фазный оркестратор: 1) Pre-Data DDL, 2) параллельная потоковая заливка данных (`SemaphoreSlim`), 3) Post-Data DDL + синхронизация автоинкрементов, 4) безопасная авто-накатка программных объектов (`FUNCTION` ➔ `VIEW` ➔ остальные) и сохранение неперенесенных объектов в `manual_review_objects.sql`.
     - **`Services/MsSql/`**: `MsSqlSchemaReader.cs`, `MsSqlTypeMapper.cs`, `MsSqlDdlGenerator.cs` (лимит ключевых колонок `NVARCHAR(450)`), `MsSqlBulkDataTransfer.cs` (`SqlBulkCopy` + `SourceToMsSqlDataReader`), `PlPgSqlToTSqlTranslator.cs`, `MySqlToTSqlTranslator.cs`.
     - **`Services/Postgres/`**: `PostgresSchemaReader.cs`, `PostgresTypeMapper.cs`, `PostgresDdlGenerator.cs` (хэширование имён > 63 символов), `PostgresBulkDataTransfer.cs` (`NpgsqlBinaryImporter`), `TSqlToPostgresTranslator.cs` (AST-транслятор на базе `ScriptDom`), `MySqlToPostgresTranslator.cs`.
     - **`Services/MySql/`**: `MySqlSchemaReader.cs`, `MySqlTypeMapper.cs`, `MySqlDdlGenerator.cs` (коллизии имён таблиц, лимиты ключей `utf8mb4`), `MySqlBulkDataTransfer.cs` (`MySqlBulkCopy` + авто-фолбэк на пакетный Multi-Row `INSERT`), `TSqlToMySqlTranslator.cs` (AST-транслятор на базе `ScriptDom`), `PlPgSqlToMySqlTranslator.cs`.

2. **`DbMigrator.Desktop` (Avalonia UI `11.2.3`, `net8.0`, Windows/Linux)**:
   - Кастомная рамка окна, тёмная тема (`Styles/AppTheme.axaml`, фон `#131314`, карточки `#1E1F20`, акцент `#A8C7FA`), плавные переходы полей ввода без мерцания.
   - 5-шаговый Мастер (`Views/Steps/` + `ViewModels/Steps/` + `MigrationSession.cs` с `connection_profiles.json` и кнопкой обмена `⇄`).

3. **`DbMigrator.Cli` (Console App, `net8.0` + `Spectre.Console`)**:
   - Автономный раннер (`CliMigrationConfig.cs` + `Program.cs`, спиннер `Spinner.Known.Ascii`, UTF-8): `--init` и `--config migration.json`.

### 2. Текущий статус и дальнейшие шаги:
- Реализованы и протестированы **все 6 направлений миграции**: `MS SQL ⇄ PostgreSQL`, `MS SQL ⇄ MySQL`, `PostgreSQL ⇄ MySQL`.
- Следующие возможные задачи: добавление четвёртой СУБД (**Oracle** через `Oracle.ManagedDataAccess.Core`) или публикация автономных релизных сборок (`dotnet publish`) под **Windows x64** и **Linux x64**.

--------------------------------------------------------------------

Мы разрабатываем приложение **DbMigrator** на **C# (.NET 8)** для миграции тяжелых баз данных между **MS SQL Server**, **PostgreSQL** и **MySQL** (с архитектурным заделом под **Oracle**).

### 1. Структура решения (`DbMigrator.sln`):
1. **`DbMigrator.Core` (Class Library, `net8.0`)**:
   - **NuGet-пакеты:** `Microsoft.Data.SqlClient` (5.2.2), `Npgsql` (8.x/9.x), `MySqlConnector` (2.6.1), `Microsoft.SqlServer.TransactSql.ScriptDom`, `SqlParserCS` (0.6.5), `Npgquery` (1.2.0 — нативная обёртка над `libpg_query`).
   - **`Abstractions/IDatabaseProviders.cs`**: единые интерфейсы провайдеров (`ISchemaReader`, `IDdlGenerator`, `IDataBulkTransfer`, `IProgrammabilityTranslator`).
   - **`Models/`**:
     - `DatabaseSchema.cs` — метаданные (`TableMetadata`, `ColumnMetadata` с `IsIdentity` и `IsComputed`, `IndexMetadata`, `ForeignKeyMetadata`, `ProgrammableObject` с `ResultColumns`).
     - `ConnectionSettings.cs` — параметры подключения и генерация строк для `MsSql`, `PostgreSql`, `MySql`, `Oracle` + ручная строка (`UseRawConnectionString`).
     - `MigrationOptions.cs` — `SchemaOnly` («Только структура»), `ConvertIdentifiersToSnakeCase` (`snake_case` / `PascalCase`), `DropTablesIfExists`, `MaxParallelTables`, `TargetSchemaOverride`.
     - `MigrationProgress.cs` — прогресс по фазам и таблицам.
   - **`Services/`**:
     - `MigrationProviderFactory.cs` — фабрика пайплайнов для всех 6 пар (`MsSql ⇄ PostgreSql`, `MsSql ⇄ MySql`, `PostgreSql ⇄ MySql`).
     - `MigrationEngine.cs` — 4-фазный оркестратор с логированием (`Logs`): 1) Pre-Data DDL, 2) параллельная потоковая заливка данных (`SemaphoreSlim`), 3) Post-Data DDL + синхронизация автоинкрементов, 4) предварительная AST-валидация (`PgNativeSyntaxValidator` для PostgreSQL, `TSql160Parser` для MS SQL) + безопасная авто-накатка объектов (`FUNCTION` ➔ `VIEW` ➔ остальные) с сохранением проблемных объектов в `manual_review_objects.sql`.
     - `SqlAstQueryRewriter.cs` — рекурсивный AST-реврайтер сложных SQL-запросов (CTE `WITH`, подзапросы, оконные функции `OVER`, `CASE`, `JOIN`, приведения типов) на базе `SqlParserCS`.
     - **`Services/MsSql/`**: `MsSqlSchemaReader.cs`, `MsSqlTypeMapper.cs`, `MsSqlDdlGenerator.cs` (`NVARCHAR(450)` для ключевых колонок), `MsSqlBulkDataTransfer.cs` (`SqlBulkCopy` + `SourceToMsSqlDataReader`), `PlPgSqlToTSqlTranslator.cs`, `MySqlToTSqlTranslator.cs`.
     - **`Services/Postgres/`**: `PostgresSchemaReader.cs`, `PostgresTypeMapper.cs`, `PostgresDdlGenerator.cs` (хэширование имён > 60 символов), `PostgresBulkDataTransfer.cs` (`NpgsqlBinaryImporter`), `TSqlToPostgresTranslator.cs` (AST-транслятор на базе `ScriptDom`), `MySqlToPostgresTranslator.cs`, `PlPgSqlNativeAstTranslator.cs` (рекурсивный обходчик JSON-AST `Npgquery.ParsePlpgsql` для процедур, функций и триггеров), `PgNativeSyntaxValidator.cs`.
     - **`Services/MySql/`**: `MySqlSchemaReader.cs`, `MySqlTypeMapper.cs`, `MySqlDdlGenerator.cs` (коллизии имён таблиц, лимиты ключей `utf8mb4`), `MySqlBulkDataTransfer.cs` (`MySqlBulkCopy` + авто-фолбэк на пакетный Multi-Row `INSERT`), `TSqlToMySqlTranslator.cs` (AST-транслятор на базе `ScriptDom`), `PlPgSqlToMySqlTranslator.cs`.

2. **`DbMigrator.Desktop` (Avalonia UI `11.2.3`, `net8.0`, Windows/Linux)**:
   - Кастомная рамка окна, тёмная тема (`Styles/AppTheme.axaml`, фон `#131314`, карточки `#1E1F20`, акцент `#A8C7FA`), плавные переходы полей ввода без мерцания.
   - 5-шаговый Мастер (`Views/Steps/` + `ViewModels/Steps/` + `MigrationSession.cs` с `connection_profiles.json` и кнопкой обмена `⇄`).

3. **`DbMigrator.Cli` (Console App, `net8.0` + `Spectre.Console`)**:
   - Автономный раннер (`CliMigrationConfig.cs` + `Program.cs`, спиннер `Spinner.Known.Ascii`, UTF-8): `--init` и `--config migration.json`.

4. **`DbMigrator.Sandbox` (Console App, `net8.0`)**:
   - Интерактивная песочница для мгновенной отладки SQL-трансляторов и AST без поднятия БД (`input.sql` ➔ выбор направления `0/1/2` ➔ вывод валидных объектов в консоль и автооткрытие `manual_review_objects.sql` при ошибках).

### 2. Текущий статус и дальнейшие шаги:
- Реализованы все **6 направлений миграции** (`MS SQL ⇄ PostgreSQL`, `MS SQL ⇄ MySQL`, `PostgreSQL ⇄ MySQL`), многоуровневый AST-разбор и песочница `DbMigrator.Sandbox`.
- Следующие задачи: отладка сложных пользовательских запросов через `DbMigrator.Sandbox`, добавление четвёртой СУБД (**Oracle** через `Oracle.ManagedDataAccess.Core`) или сборка релизных бинарников (`dotnet publish`).
