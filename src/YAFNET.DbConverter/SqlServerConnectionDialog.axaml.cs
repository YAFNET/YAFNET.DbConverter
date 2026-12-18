// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.UI;

using Avalonia.Controls;
using Avalonia.Interactivity;

using Microsoft.Data.SqlClient;

using YAF.DbConverter.SqlServer;

/// <summary>
/// Creates a connection string. The result is null if the dialog was cancelled.
/// </summary>
public partial class SqlServerConnectionDialog : Window
{
    public SqlServerConnectionDialog()
        : this(string.Empty)
    {
    }

    public SqlServerConnectionDialog(string connectionString)
    {
        this.InitializeComponent();

        // Outside of Windows integrated security requires a Kerberos setup.
        this.cbxIntegrated.IsChecked = OperatingSystem.IsWindows();

        try
        {
            if (connectionString.Length > 0)
            {
                var builder = new SqlConnectionStringBuilder(connectionString);
                this.txtServer.Text = builder.DataSource;
                this.txtUser.Text = builder.UserID;
                this.txtPassword.Text = builder.Password;
                this.cbxIntegrated.IsChecked = builder.IntegratedSecurity;
                this.cbxTrust.IsChecked = builder.TrustServerCertificate;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            // Start with empty fields if the text is not a connection string.
        }

        this.UpdateState();
    }

    private void Input_Changed(object? sender, RoutedEventArgs e)
    {
        this.UpdateState();
    }

    private void UpdateState()
    {
        this.btnConnect.IsEnabled = !string.IsNullOrWhiteSpace(this.txtServer.Text);
        this.txtUser.IsEnabled = this.txtPassword.IsEnabled = this.cbxIntegrated.IsChecked != true;
        this.cboDatabase.IsEnabled = this.cboDatabase.ItemCount > 0;
        this.btnOk.IsEnabled = this.cboDatabase.SelectedItem != null;
    }

    private async void Connect_Click(object? sender, RoutedEventArgs e)
    {
        this.IsEnabled = false;
        try
        {
            var connectionString = this.CreateConnectionString(null);
            this.cboDatabase.ItemsSource = await Task.Run(() => SqlServerDatabase.ReadDatabaseNames(connectionString));
            this.cboDatabase.SelectedIndex = this.cboDatabase.ItemCount > 0 ? 0 : -1;
        }
        catch (Exception ex)
        {
            var cause = ex.GetBaseException().Message;
            await MessageDialog.Show(
                this,
                "Not connected",
                ex.Message.Contains(cause) ? ex.Message : $"{ex.Message}\n\n{cause}");
        }
        finally
        {
            this.IsEnabled = true;
            this.UpdateState();
        }
    }

    private string CreateConnectionString(string? database)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = this.txtServer.Text?.Trim(),
            IntegratedSecurity = this.cbxIntegrated.IsChecked == true,
            TrustServerCertificate = this.cbxTrust.IsChecked == true
        };

        if (!builder.IntegratedSecurity)
        {
            builder.UserID = this.txtUser.Text?.Trim() ?? string.Empty;
            builder.Password = this.txtPassword.Text ?? string.Empty;
        }

        if (database != null)
        {
            builder.InitialCatalog = database;
        }

        return builder.ConnectionString;
    }

    private void Ok_Click(object? sender, RoutedEventArgs e)
    {
        this.Close(this.CreateConnectionString((string)this.cboDatabase.SelectedItem!));
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        this.Close(null);
    }
}
