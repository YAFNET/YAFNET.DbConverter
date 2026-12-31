// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.UI;

using System.Globalization;

using Avalonia.Controls;
using Avalonia.Interactivity;

using Serilog;

/// <summary>
/// Creates a connection string. The result is null if the dialog was cancelled.
/// </summary>
public partial class ConnectionDialog : Window
{
    private readonly DatabaseType type;

    public ConnectionDialog()
        : this(DatabaseType.SqlServer, string.Empty)
    {
    }

    public ConnectionDialog(DatabaseType type, string connectionString, bool needsDatabase = true)
    {
        this.InitializeComponent();
        this.type = type;
        this.Title = $"{type.Name} connection";
        this.pnlDatabase.IsVisible = this.btnConnect.IsVisible = needsDatabase;

        // For SQL Server the port is a part of the server name.
        var isSqlServer = type == DatabaseType.SqlServer;
        this.lblPort.IsVisible = this.txtPort.IsVisible = !isSqlServer;
        this.cbxIntegrated.IsVisible = this.cbxTrust.IsVisible = isSqlServer;

        // Start with empty fields if the text is not a connection string.
        var connection = connectionString.Length > 0 ? type.ParseConnectionString(connectionString) : null;
        this.txtServer.Text = connection?.Server;
        this.txtPort.Text = (connection?.Port ?? type.DefaultPort)?.ToString(CultureInfo.InvariantCulture);
        this.txtUser.Text = connection?.User;
        this.txtPassword.Text = connection?.Password;
        this.cbxTrust.IsChecked = connection?.TrustsServerCertificate == true;

        // Outside of Windows integrated security requires a Kerberos setup.
        this.cbxIntegrated.IsChecked = isSqlServer && (connection?.UsesIntegratedSecurity ?? OperatingSystem.IsWindows());

        this.UpdateState();
    }

    private void Input_Changed(object? sender, RoutedEventArgs e)
    {
        this.UpdateState();
    }

    private void UpdateState()
    {
        var hasPort = !this.txtPort.IsVisible || ushort.TryParse(this.txtPort.Text, CultureInfo.InvariantCulture, out _);

        this.btnConnect.IsEnabled = hasPort && !string.IsNullOrWhiteSpace(this.txtServer.Text);
        this.txtUser.IsEnabled = this.txtPassword.IsEnabled = this.cbxIntegrated.IsChecked != true;
        this.cboDatabase.IsEnabled = this.cboDatabase.ItemCount > 0;
        this.btnOk.IsEnabled = this.btnConnect.IsEnabled && (!this.pnlDatabase.IsVisible || this.cboDatabase.SelectedItem != null);
    }

    private async void Connect_Click(object? sender, RoutedEventArgs e)
    {
        this.IsEnabled = false;
        try
        {
            var connection = this.GetConnection();
            this.cboDatabase.ItemsSource = await Task.Run(() => this.type.ReadDatabaseNames(connection));
            this.cboDatabase.SelectedIndex = this.cboDatabase.ItemCount > 0 ? 0 : -1;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "The connection to {Type} failed", this.type.Name);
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

    private ServerConnection GetConnection() =>
        new(this.txtServer.Text!.Trim(), this.txtUser.Text?.Trim() ?? string.Empty, this.txtPassword.Text ?? string.Empty)
        {
            Port = this.txtPort.IsVisible ? ushort.Parse(this.txtPort.Text!, CultureInfo.InvariantCulture) : null,
            UsesIntegratedSecurity = this.cbxIntegrated.IsChecked == true,
            TrustsServerCertificate = this.cbxTrust.IsChecked == true
        };

    private void Ok_Click(object? sender, RoutedEventArgs e)
    {
        this.Close(
            this.type.CreateConnectionString(this.GetConnection() with { Database = (string?)this.cboDatabase.SelectedItem }));
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        this.Close(null);
    }
}
