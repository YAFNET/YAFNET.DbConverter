// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.UI;

using Avalonia.Controls;
using Avalonia.Interactivity;

using YAF.DbConverter.Schema;

/// <summary>
/// Selects the tables to convert. The result is null if the dialog was cancelled.
/// </summary>
public partial class TableSelectionDialog : Window
{
    private readonly List<CheckBox> boxes = [];

    public TableSelectionDialog()
        : this([])
    {
    }

    public TableSelectionDialog(IReadOnlyList<TableDefinition> tables)
    {
        this.InitializeComponent();

        foreach (var table in tables)
        {
            var box = new CheckBox
            {
                // A text block, as a plain text would lose its first underscore as access key.
                Content = new TextBlock { Text = $"{table.DisplayName} ({table.RowCount:N0} rows)" },
                Tag = (table.Schema, table.Name),
                IsChecked = true
            };
            box.Click += (_, _) => this.UpdateState();
            this.boxes.Add(box);
            this.pnlTables.Children.Add(box);
        }

        this.UpdateState();
    }

    private void UpdateState()
    {
        var count = this.boxes.Count(box => box.IsChecked == true);
        bool? someChecked = count == 0 ? false : null;
        this.cbxAll.IsChecked = count == this.boxes.Count ? true : someChecked;
        this.btnOk.IsEnabled = count > 0;
    }

    private void All_Click(object? sender, RoutedEventArgs e)
    {
        var isChecked = this.cbxAll.IsChecked == true;
        this.boxes.ForEach(box => box.IsChecked = isChecked);
        this.UpdateState();
    }

    private void Ok_Click(object? sender, RoutedEventArgs e)
    {
        this.Close(
            this.boxes.Where(box => box.IsChecked == true).Select(box => ((string Schema, string Name))box.Tag!)
                .ToHashSet());
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        this.Close(null);
    }
}
