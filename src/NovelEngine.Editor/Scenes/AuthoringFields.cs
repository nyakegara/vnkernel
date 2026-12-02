using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using NovelEngine.Domain;

namespace NovelEngine.Editor.Scenes;

internal static class AuthoringFields
{
    internal static StackPanel Labeled(string label, Control field)
    {
        AutomationProperties.SetName(field, label);
        return new StackPanel { Spacing = 4, Children = { new TextBlock { Text = label }, field } };
    }

    internal static ComboBox Select<T>(IEnumerable<T> items, Func<T, string> label, T? selected, string? name = null)
    {
        var selector = new ComboBox
        {
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            ItemsSource = items,
            ItemTemplate = new FuncDataTemplate<T>((item, _) => new TextBlock { Text = label(item) }),
            SelectedItem = selected
        };
        if (name is not null)
        {
            selector.Name = name;
        }

        return selector;
    }

    internal static ComboBox SelectScene(ProjectSnapshot project, Guid selected, string? name = null) =>
        Select(project.Scenes.Values.OrderBy(scene => scene.Name).ToArray(), scene => scene.Name,
            project.Scenes.GetValueOrDefault(selected), name);

    internal static TextBox Number(long value) => new() { Text = value.ToString(CultureInfo.CurrentCulture) };

    internal static long ReadNumber(TextBox field)
    {
        if (long.TryParse(field.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out var value))
        {
            return value;
        }

        throw new ArgumentException("Введите целое число от −9 223 372 036 854 775 808 до 9 223 372 036 854 775 807.");
    }
}
