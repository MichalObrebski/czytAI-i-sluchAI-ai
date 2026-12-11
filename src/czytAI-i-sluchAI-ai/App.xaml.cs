using System.Configuration;
using System.Data;
using System.Windows;

namespace czytAI_i_sluchAI_ai
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            SecretsLoader.Load();
            base.OnStartup(e);
        }
    }

}
