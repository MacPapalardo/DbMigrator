using System;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using DbMigrator.Desktop.ViewModels;

namespace DbMigrator.Desktop;

public class ViewLocator : IDataTemplate
{
    public Control? Build(object? param)
    {
        if (param is null) return null;

        var name = param.GetType().FullName!.Replace("ViewModel", "View", StringComparison.Ordinal);
        var type = Type.GetType(name);

        if (type != null)
        {
            return (Control)Activator.CreateInstance(type)!;
        }

        return new TextBlock { Text = "Не найдено представление: " + name };
    }

    public bool Match(object? data)
    {
        return data is ViewModelBase;
    }
}
