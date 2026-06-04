using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Windows;

namespace PPORise
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        public static string Name { get; private set; }
        public static string Version { get; private set; }
        public static string Author { get; private set; }
        public static string Description { get; private set; }
        public static bool IsBeta => true;
        public static string AutoLoginAccountKey { get; private set; }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            ParseStartupArgs(e);
#if DEBUG
            if (Debugger.IsAttached)
                Debug.WriteLine("[PPORise] Started under Visual Studio debugger — " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"));
#endif
        }

        private static void ParseStartupArgs(StartupEventArgs e)
        {
            AutoLoginAccountKey = null;
            if (e?.Args == null || e.Args.Length == 0)
                return;
            for (int i = 0; i < e.Args.Length; i++)
            {
                string a = (e.Args[i] ?? "").Trim();
                if (a.Equals("--autologin-account", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length)
                {
                    AutoLoginAccountKey = (e.Args[i + 1] ?? "").Trim();
                    i++;
                    continue;
                }
                const string Prefix = "--autologin-account=";
                if (a.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
                {
                    AutoLoginAccountKey = a.Substring(Prefix.Length).Trim();
                }
            }
            if (!string.IsNullOrWhiteSpace(AutoLoginAccountKey))
                AutoLoginAccountKey = AutoLoginAccountKey.Trim().Trim('"');
        }

        public static void InitializeVersion()
        {
            var assembly = typeof(App).Assembly;
            var assemblyName = assembly.GetName();
            Name = assemblyName.Name;
            Version = IsBeta ? assemblyName.Version.ToString(3) + "-beta3" : assemblyName.Version.ToString();
            Author = ((AssemblyCompanyAttribute)Attribute.GetCustomAttribute(assembly, typeof(AssemblyCompanyAttribute), false)).Company;
            Description = ((AssemblyDescriptionAttribute)Attribute.GetCustomAttribute(assembly, typeof(AssemblyDescriptionAttribute), false)).Description;
        }
    }
}
