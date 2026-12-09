using Avalonia.Controls;
using Avalonia.Media;
using NovelEngine.Domain;
using static NovelEngine.Editor.Scenes.AuthoringFields;

namespace NovelEngine.Editor.Scenes;

internal sealed class ConditionFields
{
    private enum Kind
    {
        None,
        Compare,
        All,
        Any
    }

    private readonly ProjectSnapshot project;
    private readonly ComboBox kind;
    private readonly StackPanel details = new() { Spacing = 8 };
    private Func<Condition?> read = () => null;

    internal ConditionFields(ProjectSnapshot project, Condition? condition, string label, string? hint = null, bool expanded = false)
    {
        this.project = project;
        kind = Select(Enum.GetValues<Kind>(), KindLabel, condition switch
        {
            CompareCondition => Kind.Compare,
            AllCondition => Kind.All,
            AnyCondition => Kind.Any,
            _ => Kind.None
        });
        var content = new StackPanel { Spacing = 8 };
        if (hint is not null)
        {
            content.Children.Add(new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap });
        }

        content.Children.Add(Labeled("Тип условия", kind));
        content.Children.Add(details);
        Control = new Expander
        {
            Header = label,
            IsExpanded = expanded,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            Content = content
        };
        Build(condition);
        kind.SelectionChanged += (_, _) => Build(null);
    }

    internal Control Control { get; }
    internal Condition? Read() => read();

    private void Build(Condition? initial)
    {
        details.Children.Clear();
        switch (kind.SelectedItem)
        {
            case Kind.Compare:
                BuildComparison(initial as CompareCondition);
                break;
            case Kind.All:
                BuildGroup(initial, all: true);
                break;
            case Kind.Any:
                BuildGroup(initial, all: false);
                break;
            default:
                read = () => null;
                break;
        }
    }

    private void BuildComparison(CompareCondition? initial)
    {
        var variables = project.Variables.Values.OrderBy(variable => variable.Name).ToArray();
        var chosen = initial is null ? variables.FirstOrDefault() : project.Variables.GetValueOrDefault(initial.VariableId);
        var variable = Select(variables, item => item.Name, chosen);
        var operand = new StackPanel { Spacing = 8 };
        details.Children.Add(Labeled("Переменная", variable));
        details.Children.Add(operand);
        PopulateValues(initial?.Operator ?? ComparisonOperator.Equal, initial?.Value);
        variable.SelectionChanged += (_, _) => PopulateValues(ComparisonOperator.Equal, null);

        void PopulateValues(ComparisonOperator operation, VariableValue? value)
        {
            operand.Children.Clear();
            var variableType = (variable.SelectedItem as VariableDefinition)?.DefaultValue ?? value;
            var operators = variableType is VariableValue.Flag
                ? [ComparisonOperator.Equal, ComparisonOperator.NotEqual]
                : Enum.GetValues<ComparisonOperator>();
            var comparison = Select(operators, OperatorLabel, operation);
            operand.Children.Add(Labeled("Сравнение", comparison));

            Func<VariableValue> readValue;
            if (variableType is VariableValue.Flag)
            {
                var flag = new CheckBox { Content = "Истина", IsChecked = value is VariableValue.Flag { Value: true } };
                operand.Children.Add(Labeled("Значение", flag));
                readValue = () => new VariableValue.Flag(flag.IsChecked == true);
            }
            else
            {
                var number = Number(value is VariableValue.Number existing ? existing.Value : 0);
                operand.Children.Add(Labeled("Значение", number));
                readValue = () => new VariableValue.Number(ReadNumber(number));
            }

            read = () => new CompareCondition(
                (variable.SelectedItem as VariableDefinition)?.Id ?? initial?.VariableId ?? Guid.Empty,
                comparison.SelectedItem is ComparisonOperator current ? current : operation,
                readValue());
        }
    }

    private void BuildGroup(Condition? initial, bool all)
    {
        var existing = initial switch
        {
            AllCondition group => group.Conditions,
            AnyCondition group => group.Conditions,
            _ => []
        };
        var children = new List<ConditionFields>();
        var rows = new StackPanel { Spacing = 8 };
        var add = new Button { Content = "Добавить условие" };
        details.Children.Add(rows);
        details.Children.Add(add);
        foreach (var child in existing)
        {
            AddChild(child);
        }

        add.Click += (_, _) => AddChild(new CompareCondition(Guid.Empty, ComparisonOperator.Equal, new VariableValue.Number(0)));
        read = () =>
        {
            var conditions = children.Select(child => child.Read()).OfType<Condition>().ToArray();
            return initial is not null && existing.SequenceEqual(conditions)
                ? initial
                : all ? new AllCondition(conditions) : new AnyCondition(conditions);
        };

        void AddChild(Condition condition)
        {
            var fields = new ConditionFields(project, condition, "Условие", expanded: true);
            var remove = new Button { Content = "Убрать условие" };
            var row = new StackPanel { Spacing = 4, Children = { fields.Control, remove } };
            remove.Click += (_, _) =>
            {
                children.Remove(fields);
                rows.Children.Remove(row);
            };
            children.Add(fields);
            rows.Children.Add(row);
        }
    }

    private static string KindLabel(Kind kind) => kind switch
    {
        Kind.None => "Без условия",
        Kind.Compare => "Сравнить переменную",
        Kind.All => "Все условия",
        Kind.Any => "Любое условие",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string OperatorLabel(ComparisonOperator operation) => operation switch
    {
        ComparisonOperator.Equal => "Равно",
        ComparisonOperator.NotEqual => "Не равно",
        ComparisonOperator.LessThan => "Меньше",
        ComparisonOperator.LessThanOrEqual => "Меньше или равно",
        ComparisonOperator.GreaterThan => "Больше",
        ComparisonOperator.GreaterThanOrEqual => "Больше или равно",
        _ => operation.ToString()
    };
}
