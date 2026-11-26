# Сквозной прототип NovelEngine — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Создать проверяемый путь от авторства небольшой сцены до проигрывания, сохранения, проверки PR вторым автором и установки самостоятельной игры.

**Architecture:** Чистое C# ядро исполняет один формат проекта, Presentation отображает его в Editor и Player. Storage обеспечивает стабильный JSON и безопасные сейвы; Collaboration изолирует Git/GitHub, Packaging собирает приложение из доверенного шаблона Player.

**Tech Stack:** .NET SDK 10.0.402, net10.0, Avalonia 12.2.0, System.Text.Json, xUnit, Git CLI/LFS, GitHub REST/device flow, Windows Credentials, Inno Setup 6.7.4.

**Spec:** `docs/superpowers/specs/2026-11-26-visual-novel-engine-design.md`; общий маршрут `docs/superpowers/plans/2026-11-26-engine-roadmap.md`.

## Global Constraints

- Первая платформа редактора и игры — Windows; первый RID win-x64.
- C#/.NET, Avalonia для интерфейса редактора и отдельное ядро исполнения; готовый игровой движок не используется.
- Реплики и выборы без таймера; сохранение/загрузка без отката.
- Один язык новеллы, редактор на русском; постоянные ID текстов.
- Публичные репозитории; настоящие PR; оба автора равноправны.
- Сохранение, отправка ветки и объединение — отдельные действия; без интернета локальная работа доступна.
- Просмотр PR не изменяет текущую работу. Токены не попадают в проект, игру, аргументы процессов и логи.
- Полный продукт определяется спецификацией; этот план реализует только первый этап, а не вычёркивает остальные функции.

## Review Focus

- Кириллица/пробелы в путях и кавычки в тексте не ломают хранение и вызовы процессов: тесты 1, 6 и 9.
- Падение посреди сохранения оставляет рабочий исходный проект/сейв: тесты 1 и 4.
- Условия скрыли все ответы или команды зациклились без ожидания: runtime останавливается с объяснением, тест 3.
- Новый commit в PR между просмотром и принятием не объединяется незаметно: тест 8.
- GitHub/LFS недоступны или файл является LFS pointer: локальное редактирование работает, предпросмотр сообщает отсутствие ресурса; тесты 5–8.

## Структура файлов

Создать `NovelEngine.slnx` и проекты `src/NovelEngine.{Domain,Runtime,Storage,Presentation,Editor,Player,Collaboration,Packaging}`. Presentation/Editor/Player используют Avalonia; ядро не ссылается на них. Unit/integration тесты размещать в соответствующих `tests/NovelEngine.*.Tests`; UI — `tests/NovelEngine.Ui.Tests`. Для тестов не использовать production-токены и рабочие репозитории пользователя.

Конфигурация: `global.json`, `Directory.Build.props`, `Directory.Packages.props`, `NuGet.config`, `.gitignore`, lock-файлы проектов. Не задавать SourceLink/URL выдуманного репозитория. Все версии тестовых библиотек выбрать один раз из совместимых стабильных пакетов при первом restore и записать точными числами, без floating ranges; API этих библиотек не является контрактом продукта.

### Task 1: Формат проекта и безопасное хранение

**Files:** `src/NovelEngine.Domain/ProjectModel.cs`, `src/NovelEngine.Storage/ProjectStore.cs`, `tests/NovelEngine.Storage.Tests/ProjectStoreTests.cs`; конфигурация и solution из структуры выше.

**Interfaces:** `ProjectDocument(Guid Id, string Title, Guid EntrySceneId, int FormatVersion, string StoryVersion)`; `SceneDocument(Guid Id, string Name, IReadOnlyList<StoryCommand> Commands)`; `ProjectSnapshot` объединяет манифест, сцены, определения переменных и каталог ресурсов. `VariableValue` — Number(long)/Flag(bool), `VariableDefinition` — Id/Name/DefaultValue, `AssetDefinition` — Id/RelativePath/Kind. В task 1 определить абстрактный `StoryCommand(Guid Id)` и пустую сцену, в task 2 добавить конкретные команды. `Task<ProjectSnapshot> ProjectStore.LoadAsync(string root, CancellationToken ct)`; `Task ProjectStore.SaveAsync(string root, ProjectSnapshot project, CancellationToken ct)`.

Файлы новеллы: `project.json`, `scenes/<scene-id>.json`, `variables.json`, `assets.json`, `assets/<asset-id>.<ext>`. GUID записываются строчными D-строками; текст имеет отдельный TextId внутри команды. Порядок свойств/каталогов стабилен, команды не сортируются. Неизвестную будущую версию не пересохранять. Запись временного файла на том же томе, журнал транзакции многофайлового сохранения в игнорируемом `.novelengine/`, восстановление незавершённой транзакции до открытия.

- [ ] Создать solution/test project и красные тесты `RoundTripPreservesIdsAndCyrillicText` (равенство ID/текста), `SecondSaveProducesNoDiff` (равенство байтов), `InterruptedMultiFileSaveRecoversPreviousSnapshot` (все документы одной ревизии), `NewerFormatIsNotWritten` (исходные байты неизменны), `AssetPathCannotEscapeProject` (ошибка на `../` и абсолютный путь).
- [ ] Выполнить `dotnet test tests/NovelEngine.Storage.Tests`; убедиться, что проверки отсутствующей реализации падают после успешного restore, а не выдавать ошибку сети за RED.
- [ ] Реализовать указанные модели/хранилище и фиксацию зависимостей. В тестах внедрять fault-injection файлового слоя, production работает с FileStream.
- [ ] Повторить команду; все тесты зелёные, повторная запись не меняет чистое Git-дерево в временной тестовой репе.
- [ ] Проверить diff и создать отдельный commit, если репозиторий уже инициализирован. До появления репозитория отмечать отсутствие commit, не инициализировать удалённый автоматически.

### Task 2: Команды и условия прототипа

**Files:** `src/NovelEngine.Domain/StoryCommand.cs`, `src/NovelEngine.Domain/Condition.cs`, `src/NovelEngine.Storage/ProjectValidator.cs`, `tests/NovelEngine.Domain.Tests/StoryValidationTests.cs`.

**Interfaces:** discriminated records `SayCommand`, `SetNumberCommand`, `AddNumberCommand`, `SetFlagCommand`, `ChoiceCommand`, `JumpCommand`, `SetBackgroundCommand`, `EndCommand`, каждый с `Guid Id`. Say/ответ выбора содержат `Guid TextId` и текст. `ChoiceOption` имеет Id, TextId/текст, Condition и target SceneId; изменения переменных выбранного пути выполняются командами целевой сцены. SetBackground содержит AssetId. Все команды имеют необязательное условие исполнения. `Condition` — сравнение типизированной переменной или All/Any дочерних условий; bool не преобразуется в число. `IReadOnlyList<Diagnostic> ProjectValidator.Validate(ProjectSnapshot project)`, диагностике нужны SceneId/CommandId, код и русское сообщение.

- [ ] Написать `MissingJumpTargetIsReported` (точный ID команды), `WrongVariableTypeIsRejected`, `DuplicateEntityIdIsRejected`, `AllAndAnyEvaluateCorrectly`, `IntegerOverflowIsReported` (отсутствие wraparound).
- [ ] Запустить `dotnet test tests/NovelEngine.Domain.Tests`, зафиксировать ожидаемое падение.
- [ ] Реализовать типы, JSON discriminator и валидацию; неизвестный discriminator сохранять как непрозрачную команду для редактора и блокировать исполнение/сборку с диагностикой.
- [ ] Повторить тесты; round-trip task 1 также проходит. Commit после проверки diff.

### Task 3: Детерминированный runtime

**Files:** `src/NovelEngine.Runtime/StorySession.cs`, `src/NovelEngine.Runtime/RuntimeSnapshot.cs`, `tests/NovelEngine.Runtime.Tests/StorySessionTests.cs`.

**Interfaces:** `StorySession(ProjectSnapshot project, IReadOnlyDictionary<Guid, VariableValue>? initialValues = null)`; `RuntimeSnapshot Start()`; `RuntimeSnapshot Advance()`; `RuntimeSnapshot Choose(Guid optionId)`; `RuntimeSnapshot Capture()`; `RuntimeSnapshot Restore(RuntimeSnapshot snapshot)`. Snapshot содержит SceneId, ожидающий CommandId, переменные, активную реплику/варианты, StageState и статус Waiting/Ended/Faulted. На ожидании state находится до пользовательского продолжения, повторный показ не выполняет предыдущую арифметику.

- [ ] Написать `ChoiceChangesRouteAndFlags` (выбор ведёт в нужную сцену), `AdvanceDoesNotSkipChoice`, `UnknownOptionDoesNotMutateState`, `NoVisibleChoiceProducesDiagnostic`, `NonInteractiveLoopStops` (10 000 команд без ожидания → Faulted).
- [ ] Выполнить `dotnet test tests/NovelEngine.Runtime.Tests` и увидеть RED.
- [ ] Реализовать синхронное исполнение без I/O, часов и UI; Stop/Restart — создание новой сессии, отката нет. Запретить изменения при Faulted/Ended понятной ошибкой.
- [ ] Повторить тесты runtime/domain/storage, проверить одинаковый результат одинаковых входов. Commit.

### Task 4: Минимальный сейв и восстановление

**Files:** `src/NovelEngine.Storage/SaveStore.cs`, `src/NovelEngine.Storage/SaveCompatibility.cs`, `tests/NovelEngine.Storage.Tests/SaveStoreTests.cs`.

**Interfaces:** `SaveEnvelope(Guid ProjectId, int SaveFormatVersion, string StoryVersion, RuntimeSnapshot State)`; `Task SaveStore.WriteAsync(string profileRoot, string slotId, SaveEnvelope save, CancellationToken ct)`; `Task<SaveEnvelope> SaveStore.ReadAsync(string profileRoot, string slotId, CancellationToken ct)`; `CompatibilityResult SaveCompatibility.Check(ProjectSnapshot project, SaveEnvelope save)`. На прототипе один ручной слот; полный UI слотов и миграции — этап 2. Профиль `%LOCALAPPDATA%/NovelEngine/Games/<project-id>/` не зависит от каталога установки.

- [ ] Написать `RestoreChoiceDoesNotRepeatAddNumber`, `TextEditAndSceneRenameKeepSaveValid`, `DifferentProjectSaveIsRejected`, `DeletedCommandRequiresMigration`, `InterruptedWriteKeepsPreviousSave`.
- [ ] Запустить `dotnet test tests/NovelEngine.Storage.Tests`, подтвердить падение новых тестов.
- [ ] Реализовать атомарный файл сейва с backup; Restore проверяет ссылки и типы до изменения сессии. Для удалённой точки сообщить необходимость миграции, не подменять молча началом игры.
- [ ] Повторить проверки всех трёх модулей. Commit.

### Task 5: Общий визуальный слой и локальный редактор

**Files:** `src/NovelEngine.Presentation/StoryView.axaml`, `src/NovelEngine.Editor/Scenes/SceneEditorViewModel.cs`, `src/NovelEngine.Editor/Scenes/SceneEditorView.axaml`, `src/NovelEngine.Player/MainWindow.axaml`, `tests/NovelEngine.Ui.Tests/SceneAuthoringTests.cs`.

**Interfaces:** StoryView отображает RuntimeSnapshot и выдаёт события AdvanceRequested/OptionChosen(Guid). `SceneEditorViewModel.Open(ProjectSnapshot project, Guid sceneId)`, `ApplyEdit(StoryCommand replacement)`, `SaveAsync(CancellationToken ct)`, `StartPreview()`. Список/поля работают с моделью документа, не генерируют C#.

Прототип поддерживает создание проекта, сцен, числовой переменной/флага, всех команд task 2, редактирование/порядок команд, сохранение, запуск и остановку предпросмотра, ручной save/load. Stage 16:9 с текстом и одним фоном PNG/JPEG; каталог импорта проверяет тип и копирует ресурс по AssetId. Полные персонажи/граф/звук — этап 2. Общая StageState содержит BackgroundAssetId и коллекцию ActorState, пока пустую.

- [ ] Написать headless UI-тесты `AuthorCanCreateChoiceWithoutCode` (модель и сохранённый файл содержат два ответа), `EditorAndPlayerRenderSameSnapshot`, `MissingAssetShowsDiagnosticNotCrash`, `PreviewDoesNotModifyProject`. Проверить через `dotnet test tests/NovelEngine.Ui.Tests`; RED до реализации.
- [ ] Реализовать минимальную русскую оболочку на стандартных Avalonia controls, без дизайна финального продукта. Не добавлять редактор схемы нод в прототип.
- [ ] Повторить headless тесты; вручную открыть окно и проверить кириллицу, ввод/выбор/скролл и фон. Данные для smoke создать в временной папке, не в репозитории движка.
- [ ] Проверить цикл создать → закрыть → открыть → проиграть → сейв → перезапустить → загрузить. Commit.

### Task 6: Безопасная обёртка Git и рабочие ветки

**Files:** `src/NovelEngine.Collaboration/Git/GitWorkspace.cs`, `src/NovelEngine.Collaboration/Git/GitProcess.cs`, `tests/NovelEngine.Collaboration.Tests/GitWorkspaceTests.cs`.

**Interfaces:** `Task<WorkspaceStatus> GetStatusAsync(string root, CancellationToken ct)`; `Task BeginChangeAsync(string root, string title, CancellationToken ct)`; `Task<CommitId> CommitAsync(string root, string message, CancellationToken ct)`; `Task PushAsync(string root, CancellationToken ct)`; `Task FetchAsync(string root, CancellationToken ct)`. Ветки `changes/<guid>`, пользовательское имя хранится описанием. Тип CommitId содержит полный SHA, не branch name.

- [ ] В временных локальных bare/origin и двух clone написать `CyrillicAndSpacesPathsWork`, `OfflineCommitDoesNotRequireRemote`, `FetchDoesNotOverwriteDirtyFiles`, `OnlyProjectFilesAreCommitted`, `LfsUnavailableProducesRecoverableStatus`.
- [ ] Выполнить `dotnet test tests/NovelEngine.Collaboration.Tests --filter GitWorkspaceTests`, ожидать RED.
- [ ] Реализовать Git через ArgumentList без shell; ограничить origin HTTPS GitHub и локальными remotes в тестовом адаптере; не выполнять хуки/фильтры из непроверенного проекта. LFS-фильтр регистрировать приложением, не исполнять произвольный config. В прототипе использовать найденный Git/LFS; отсутствие показывать с настройкой пути. Управляемая поставка — этап 3.
- [ ] Проверить изоляцию токена: credential helper только через контролируемый канал и системное хранилище, без URL/аргументов с секретом. Повторить тесты, убедиться в чистоте реальной рабочей папки. Commit.

### Task 7: Вход и GitHub PR API

**Files:** `src/NovelEngine.Collaboration/GitHub/GitHubSession.cs`, `src/NovelEngine.Collaboration/GitHub/PullRequestClient.cs`, `src/NovelEngine.Collaboration/Credentials/WindowsCredentialStore.cs`, `tests/NovelEngine.Collaboration.Tests/GitHubClientTests.cs`.

**Interfaces:** `Task<DeviceAuthorization> BeginSignInAsync(CancellationToken ct)`; `Task<UserIdentity> CompleteSignInAsync(DeviceAuthorization authorization, CancellationToken ct)`; `Task<PullRequestInfo> CreateAsync(RepositoryId repo, string head, string baseBranch, string title, string body, CancellationToken ct)`; `Task<IReadOnlyList<PullRequestInfo>> ListAsync(RepositoryId repo, CancellationToken ct)`; `Task<PullRequestInfo> GetAsync(RepositoryId repo, int number, CancellationToken ct)`; `Task AddCommentAsync(RepositoryId repo, int number, string body, CancellationToken ct)`; `Task<MergeResult> MergeAsync(RepositoryId repo, int number, CommitId expectedHead, CancellationToken ct)`. RepositoryId содержит owner/name; PullRequestInfo содержит number/title/body/author/base branch/BaseSha/HeadSha/state/mergeability; остальные transport DTO отображают документированные ответы GitHub, не используются как формат проекта.

- [ ] Через подставной HttpMessageHandler написать `DeviceFlowHonorsPollIntervalAndSlowDown`, `DeniedOrExpiredLoginLeavesNoCredential`, `ExpiredTokenKeepsLocalProjectUsable`, `PullRequestsFollowPagination`, `MergePassesReviewedHeadSha`, `LogsNeverContainCredentials`.
- [ ] Запустить `dotnet test tests/NovelEngine.Collaboration.Tests --filter GitHubClientTests`, получить RED.
- [ ] Реализовать HttpClient с GitHub Accept/User-Agent, cancellation, пагинацией и типизированными ошибками. public_repo, client ID задаётся конфигурацией сборки редактора, не файлом новеллы. Если client ID отсутствует — честный статус «Подключение GitHub не настроено», локальные функции доступны. Успех входа проверяет `/user`.
- [ ] Проверить тесты. Живой вход возможен после регистрации OAuth app с device flow, без client secret в дистрибутиве; не запрашивать у пользователя токен в чате. Commit.

### Task 8: PR в редакторе и изолированный просмотр

**Files:** `src/NovelEngine.Editor/Collaboration/ChangesViewModel.cs`, `src/NovelEngine.Collaboration/Reviews/ReviewWorkspace.cs`, `src/NovelEngine.Collaboration/Reviews/SceneDiff.cs`, `tests/NovelEngine.Collaboration.Tests/ReviewWorkflowTests.cs`.

**Interfaces:** `Task<ReviewRevision> ReviewWorkspace.OpenAsync(RepositoryId repo, int number, CancellationToken ct)` возвращает BaseSha/HeadSha и отдельный read-only ProjectSnapshot; `IReadOnlyList<EntityChange> SceneDiff.Compare(ProjectSnapshot before, ProjectSnapshot after)`; `Task<MergeResult> AcceptAsync(ReviewRevision reviewed, CancellationToken ct)`.

- [ ] Написать `ReviewPreviewLeavesDirtyWorktreeUntouched`, `ChangedHeadRequiresReviewAgain`, `ChangedBaseRechecksMergeability`, `NetworkFailureDoesNotLoseDraft`, `DiffUsesIdsNotNames`, `LfsPointerIsNotPassedToImageDecoder`. RED через `dotnet test tests/NovelEngine.Collaboration.Tests --filter ReviewWorkflowTests`.
- [ ] Реализовать отдельный cache checkout без запуска хуков/расширений; просматривать и проигрывать именно reviewed HeadSha. Минимальный diff: сцены/команды/тексты, общие PR comments; полная семантика замечаний/картинки/конфликты — этап 3. Для несовместимых изменений показать блокировку автоматического merge, не кнопку, которая затирает чужое.
- [ ] Подключить UI: локальное сохранение → commit/push → создать PR; список PR → diff → предпросмотр → комментарий → принять с expectedHead. Для base использовать реальную default branch репозитория, не предполагать main.
- [ ] Пройти сценарий через fake HTTP + два локальных clone; затем живой smoke двумя аккаунтами в специально выбранном публичном тестовом репозитории. Без внешних предпосылок пометить live smoke как BLOCKED, остальную работу продолжать. Commit.

### Task 9: Установщик самостоятельной игры

**Files:** `src/NovelEngine.Packaging/GameBuilder.cs`, `src/NovelEngine.Packaging/Templates/Game.iss`, `tests/NovelEngine.Packaging.Tests/GameBuilderTests.cs`, `tools/Build-PlayerTemplate.ps1`.

**Interfaces:** `Task<BuildArtifact> GameBuilder.BuildAsync(ProjectSnapshot project, BuildOptions options, CancellationToken ct)`, options: выходная папка, версия, имя, автор, иконка, путь к проверенному ISCC. BuildArtifact возвращает setup path, project ID/version, SHA-256 и отчёт.

- [ ] Написать `BuildExcludesGitSecretsAndSaves`, `CyrillicQuotesAndNewlinesCannotInjectInstallerScript`, `AppIdIsStableAcrossVersions`, `ExistingOutputIsNotDestroyedOnFailure`, `SourceProjectCannotProvideExecutableBuildSteps`. Запуск `dotnet test tests/NovelEngine.Packaging.Tests`, RED.
- [ ] Реализовать trusted Player template из текущего исходника движка: при разработке `dotnet publish` self-contained win-x64 без trimming/single-file; build pipeline готовит шаблон для editor. Никогда не запускать csproj/скрипты из проекта новеллы. Новелла даёт только проверенные данные и ресурсы. Перед упаковкой блокировать ошибки и недостающие LFS assets.
- [ ] Inno: `PrivilegesRequired=lowest`, постоянный AppId из ProjectId, `{localappdata}/Programs/NovelEngine/<project-id>`; сейвы отдельно по task 4. Все подстановки экранировать как Inno-значения, не вставлять произвольные директивы; несовместимую строку отклонять объяснением. Черновик собирается в отдельной staging-папке, готовый результат переносится после успеха.
- [ ] Повторить тесты; при доступном ISCC собрать и установить тестовую игру, закрыть, установить новую версию и проверить сейв. Отдельно проверить чистую Windows без .NET/Git/редактора. Отсутствие VM или ISCC явно указать как непроведённую проверку. Commit.

### Task 10: Приёмка прототипа и план следующего этапа

**Files:** `docs/verification/foundation-results.md`, `tests/Fixtures/BranchingNovel/` с собственными тестовыми ресурсами, без сторонних нелицензированных картинок.

**Interfaces:** новых production API нет. Итог фиксирует доказанные контракты и изменения, нужные до расширения.

- [ ] Создать fixture из трёх сцен: начальная реплика → выбор с изменением числа/флага → два исхода; добавить фон и русский текст. Отдельная версия fixture меняет текст/имя сцены без смены ID для старого сейва.
- [ ] Выполнить `dotnet restore --locked-mode`, `dotnet build NovelEngine.slnx -c Release --no-restore`, `dotnet test NovelEngine.slnx -c Release --no-build`. Зафиксировать результаты, не писать PASS для отсутствующих тестов/живых проверок.
- [ ] Пройти ручной путь авторства/PR/сейва/установки по задачам 5, 8, 9. Для blocked live/VM checks перечислить точную предпосылку, не считать полный критерий этапа достигнутым.
- [ ] Провести self-review по согласованной спецификации и независимую проверку кода по выбранному режиму исполнения. Исправить потери данных/утечки/несовпадения редактора и Player до расширения функций.
- [ ] Записать технический план этапа 2 на основе проверенных API; полные GitHub функции и обновления остаются обязательными этапами 3–4. Не объявлять прототип готовым движком.

## Self-review плана

- Все требования спецификации сопоставлены четырём этапам общего маршрута; отсутствие звука/графа/обновлений в прототипе — порядок выполнения, не изменение продукта.
- Storage возвращает ProjectSnapshot; Runtime принимает его и производит RuntimeSnapshot; Presentation и сейвы работают с тем же снимком.
- Постоянный ProjectId одновременно определяет профиль, идентичность сохранения и AppId установщика; название не используется как идентичность.
- Пять рисков Review Focus закреплены тестами конкретных задач.
- Внешние входы/создание репозитория/публикация не выполняются при написании плана. Существующий рабочий каталог содержит только документацию, Git-история пока отсутствует.
