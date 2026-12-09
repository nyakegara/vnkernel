using Avalonia.Controls;
using Avalonia.Media;
using NovelEngine.Domain;
using NovelEngine.Presentation;
using static NovelEngine.Editor.Scenes.AuthoringFields;

namespace NovelEngine.Editor.Scenes;

internal sealed class CommandFields
{
    private readonly ProjectSnapshot project;
    private readonly Guid sceneId;
    private readonly StackPanel panel = new() { Spacing = 10 };
    private readonly Func<StoryCommand> read;

    internal CommandFields(ProjectSnapshot project, Guid sceneId, StoryCommand command)
    {
        this.project = project;
        this.sceneId = sceneId;
        read = command switch
        {
            SayCommand say => Say(say),
            ChoiceCommand choice => Choice(choice),
            SetNumberCommand set => Numeric(set.VariableId, set.Value, (id, value) => set with { VariableId = id, Value = value }),
            AddNumberCommand add => Numeric(add.VariableId, add.Amount, (id, value) => add with { VariableId = id, Amount = value }),
            SetFlagCommand flag => Flag(flag),
            JumpCommand jump => Jump(jump),
            SetBackgroundCommand background => Background(background),
            _ => () => command
        };

        if (command is OpaqueCommand)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "Редактор не поддерживает этот тип команды.",
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        if (command is EndCommand)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "Завершает прохождение в этой точке. Поставьте команду после последней реплики нужной ветки.",
                TextWrapping = TextWrapping.Wrap
            });
        }

        var condition = new ConditionFields(project, command.Condition, "Условие выполнения",
            "Команда выполнится, когда условие верно. Иначе история перейдёт к следующей команде.");
        panel.Children.Add(condition.Control);
        var readFields = read;
        read = () => readFields() with { Condition = condition.Read() };
    }

    internal Control Control => panel;
    internal StoryCommand Read() => read();

    internal static StoryCommand Create(CommandKind kind, SceneDocument scene, ProjectSnapshot project)
    {
        var id = Guid.NewGuid();
        var number = project.Variables.Values.FirstOrDefault(variable => variable.DefaultValue is VariableValue.Number)?.Id ?? Guid.Empty;
        var flag = project.Variables.Values.FirstOrDefault(variable => variable.DefaultValue is VariableValue.Flag)?.Id ?? Guid.Empty;
        return kind switch
        {
            CommandKind.Say => new SayCommand(id, Guid.NewGuid(), ""),
            CommandKind.Choice => new ChoiceCommand(id, []),
            CommandKind.SetNumber => new SetNumberCommand(id, number, 0),
            CommandKind.AddNumber => new AddNumberCommand(id, number, 0),
            CommandKind.SetFlag => new SetFlagCommand(id, flag, true),
            CommandKind.Jump => new JumpCommand(id, scene.Id),
            CommandKind.SetBackground => new SetBackgroundCommand(id,
                project.Assets.Values.FirstOrDefault(asset => asset.Kind == ImageAssetFiles.Kind)?.Id ?? Guid.Empty),
            CommandKind.End => new EndCommand(id),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }

    internal static string Label(CommandKind kind) => kind switch
    {
        CommandKind.Say => "Реплика",
        CommandKind.Choice => "Выбор ответа",
        CommandKind.SetNumber => "Задать число",
        CommandKind.AddNumber => "Прибавить число",
        CommandKind.SetFlag => "Установить флаг",
        CommandKind.Jump => "Перейти к сцене",
        CommandKind.SetBackground => "Показать фон",
        CommandKind.End => "Закончить историю",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static string Caption(StoryCommand command) => command switch
    {
        SayCommand say when !string.IsNullOrWhiteSpace(say.Text) => $"Реплика · {say.Text}",
        SayCommand => Label(CommandKind.Say),
        ChoiceCommand choice => $"Выбор ответа · {choice.Options.Count}",
        SetNumberCommand => Label(CommandKind.SetNumber),
        AddNumberCommand => Label(CommandKind.AddNumber),
        SetFlagCommand => Label(CommandKind.SetFlag),
        JumpCommand => Label(CommandKind.Jump),
        SetBackgroundCommand => Label(CommandKind.SetBackground),
        EndCommand => Label(CommandKind.End),
        OpaqueCommand opaque => $"Неизвестная команда · {opaque.Discriminator}",
        _ => "Неизвестная команда"
    };

    private Func<StoryCommand> Say(SayCommand command)
    {
        var text = new TextBox { Name = "CommandText", Text = command.Text, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(Labeled("Текст реплики", text));
        return () => command with { Text = text.Text ?? "" };
    }

    private Func<StoryCommand> Choice(ChoiceCommand command)
    {
        var options = new List<(StackPanel Row, Func<ChoiceOption> Read)>();
        var rows = new StackPanel { Spacing = 12 };
        var add = new Button { Name = "AddOptionButton", Content = "Добавить ответ" };
        var index = 0;
        foreach (var option in command.Options)
        {
            AddOption(option);
        }

        add.Click += (_, _) => AddOption(new ChoiceOption(Guid.NewGuid(), Guid.NewGuid(), "", sceneId));
        panel.Children.Add(rows);
        panel.Children.Add(add);

        return () =>
        {
            var updated = options.Select(option => option.Read()).ToArray();
            return updated.SequenceEqual(command.Options) ? command : command with { Options = Array.AsReadOnly(updated) };
        };

        void AddOption(ChoiceOption? option)
        {
            var optionIndex = index++;
            var row = new StackPanel { Spacing = 6 };
            Func<ChoiceOption> readOption;
            if (option is null)
            {
                row.Children.Add(new TextBlock
                {
                    Name = $"InvalidOption{optionIndex}",
                    Text = "Пустой ответ. Уберите его перед запуском истории.",
                    TextWrapping = TextWrapping.Wrap
                });
                readOption = () => null!;
            }
            else
            {
                var text = new TextBox { Name = $"OptionText{optionIndex}", Text = option.Text };
                var target = SelectScene(project, option.TargetSceneId, $"OptionTarget{optionIndex}");
                var condition = new ConditionFields(project, option.Condition, "Условие показа ответа",
                    "Ответ появится, когда условие верно. Например, если доверие больше 2.");
                row.Children.Add(Labeled("Текст ответа", text));
                row.Children.Add(Labeled("Сцена перехода", target));
                row.Children.Add(condition.Control);
                readOption = () => option with
                {
                    Text = text.Text ?? "",
                    TargetSceneId = (target.SelectedItem as SceneDocument)?.Id ?? option.TargetSceneId,
                    Condition = condition.Read()
                };
            }

            var remove = new Button { Name = $"RemoveOption{optionIndex}", Content = "Убрать ответ" };
            remove.Click += (_, _) =>
            {
                options.Remove((row, readOption));
                rows.Children.Remove(row);
            };
            row.Children.Add(remove);
            options.Add((row, readOption));
            rows.Children.Add(row);
        }
    }

    private Func<StoryCommand> Numeric(Guid id, long value, Func<Guid, long, StoryCommand> create)
    {
        var variable = Variables(id, typeof(VariableValue.Number));
        var number = Number(value);
        panel.Children.Add(Labeled("Числовая переменная", variable));
        panel.Children.Add(Labeled("Значение", number));
        return () => create((variable.SelectedItem as VariableDefinition)?.Id ?? id, ReadNumber(number));
    }

    private Func<StoryCommand> Flag(SetFlagCommand command)
    {
        var variable = Variables(command.VariableId, typeof(VariableValue.Flag));
        var value = new CheckBox { Content = "Истина", IsChecked = command.Value };
        panel.Children.Add(Labeled("Флаг", variable));
        panel.Children.Add(Labeled("Значение", value));
        return () => command with { VariableId = (variable.SelectedItem as VariableDefinition)?.Id ?? command.VariableId,
            Value = value.IsChecked == true };
    }

    private Func<StoryCommand> Jump(JumpCommand command)
    {
        var scene = SelectScene(project, command.TargetSceneId);
        panel.Children.Add(Labeled("Сцена перехода", scene));
        return () => command with { TargetSceneId = (scene.SelectedItem as SceneDocument)?.Id ?? command.TargetSceneId };
    }

    private Func<StoryCommand> Background(SetBackgroundCommand command)
    {
        var images = project.Assets.Values.Where(asset => asset.Kind == ImageAssetFiles.Kind).ToArray();
        var select = Select(images, asset => Path.GetFileName(asset.RelativePath),
            images.FirstOrDefault(asset => asset.Id == command.AssetId));
        panel.Children.Add(Labeled("Изображение", select));
        return () => command with { AssetId = (select.SelectedItem as AssetDefinition)?.Id ?? command.AssetId };
    }

    private ComboBox Variables(Guid id, Type type)
    {
        var variables = project.Variables.Values.Where(variable => variable.DefaultValue.GetType() == type)
            .OrderBy(variable => variable.Name).ToArray();
        return Select(variables, variable => variable.Name, variables.FirstOrDefault(variable => variable.Id == id));
    }
}
