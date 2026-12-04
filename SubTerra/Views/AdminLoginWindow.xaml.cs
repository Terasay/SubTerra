using System.ComponentModel;
using System.Windows;
using SubTerra.Services;
using static SubTerra.Localization.InterfaceLanguage;

namespace SubTerra.Views;

public partial class AdminLoginWindow : Window
{
    private readonly AdminAccessService _access;
    private readonly bool _setup;
    private bool _submitting;
    public AdminLoginWindow(AdminAccessService access)
    {
        _access = access;
        _setup = !access.IsConfigured;
        InitializeComponent();
        if (_setup)
        {
            Heading.Text = Translate("Создать администратора");
            Explanation.Text = Translate("Задайте пароль для входа на этом компьютере. Используйте от 10 до 128 символов.");
            LoginBox.IsReadOnly = true;
            ConfirmationPanel.Visibility = Visibility.Visible;
            SubmitButton.Content = Translate("Создать и войти");
        }
        Loaded += (_, _) => PasswordBox.Focus();
    }
    private async void Submit_Click(object sender, RoutedEventArgs e)
    {
        if (_submitting) return;
        if (_setup && PasswordBox.Password != ConfirmationBox.Password)
        { ErrorText.Text = Translate("Пароли не совпадают."); return; }
        _submitting = true;
        SubmitButton.IsEnabled = CancelButton.IsEnabled = false;
        ErrorText.Text = Translate("Проверка учётной записи…");
        try
        {
            var result = _setup ? await _access.CreateAdministratorAsync(PasswordBox.Password) :
                await _access.LoginAsync(LoginBox.Text, PasswordBox.Password);
            _submitting = false;
            ErrorText.Text = Translate(result.Message);
            if (result.Success) DialogResult = true;
        }
        catch { ErrorText.Text = Translate("Не удалось выполнить вход. Попробуйте ещё раз."); }
        finally
        {
            _submitting = false;
            PasswordBox.Clear(); ConfirmationBox.Clear();
            SubmitButton.IsEnabled = CancelButton.IsEnabled = true;
        }
    }
    private void Window_Closing(object? sender, CancelEventArgs e) { if (_submitting) e.Cancel = true; }
}
