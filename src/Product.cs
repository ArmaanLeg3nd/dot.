using System.Reflection;

[assembly: AssemblyTitle(DotWidget.Product.Name)]
[assembly: AssemblyProduct(DotWidget.Product.Name)]
[assembly: AssemblyDescription("Windows workflow viewer for Codex")]

namespace DotWidget
{
    internal static class Product
    {
        public const string Name = "dot.";
        public const string DataDirectory = ".dot-widget";
    }
}
