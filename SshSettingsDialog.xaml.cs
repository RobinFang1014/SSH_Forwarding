using System.Windows;
using BIOSForwardManager.Models;
using BIOSForwardManager.Services;

namespace BIOSForwardManager;

/// <summary>編輯 SSH 主連線設定（User/Host/Port）。保存成功時 <see cref="Result"/> 回傳新的 SshConfig。</summary>
public partial class SshSettingsDialog : Window
{
    public SshConfig? Result { get; private set; }

    private readonly SshConfig _current;

    public SshSettingsDialog(SshConfig current)
    {
        InitializeComponent();
        _current = current;
        UserBox.Text = current.User;
        HostBox.Text = current.Host;
        PortBox.Text = current.Port;
        HostKeyBox.Text = current.HostKey;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(UserBox.Text) || string.IsNullOrWhiteSpace(HostBox.Text))
        {
            MessageBox.Show("User and Host are required.", "Validation Error");
            return;
        }
        if (!string.IsNullOrWhiteSpace(PortBox.Text) && !int.TryParse(PortBox.Text, out _))
        {
            MessageBox.Show("Port must be a number.", "Validation Error");
            return;
        }
        string host = HostBox.Text.Trim();
        string port = PortBox.Text.Trim();
        string hostKey = SshService.NormalizeHostKey(HostKeyBox.Text);

        // 換了 server 但沒有改指紋 → 舊指紋不適用，清空並於下次連線重新確認
        bool serverChanged = !string.Equals(host, _current.Host, StringComparison.OrdinalIgnoreCase)
            || port != _current.Port;
        if (serverChanged && hostKey == SshService.NormalizeHostKey(_current.HostKey)) hostKey = "";

        Result = new SshConfig
        {
            User = UserBox.Text.Trim(),
            Host = host,
            Port = port,
            HostKey = hostKey
        };
        DialogResult = true;
    }
}
