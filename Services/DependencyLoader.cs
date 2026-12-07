using System;
using System.IO;
using System.Reflection;
using System.Threading;

namespace System.Runtime.CompilerServices
{
    /// <summary>netstandard2.1 里没有这个特性，自己声明一份让编译器识别 ModuleInitializer。</summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    internal sealed class ModuleInitializerAttribute : Attribute
    {
    }
}

namespace BabepediaEnricher
{
    /// <summary>
    /// 把 SixLabors.ImageSharp 打进插件的 DLL 里。这样插件目录里只需要放一个 BabepediaEnricher.dll，
    /// 不会像以前的 Newtonsoft 那样因为缺文件导致整个插件加载失败。
    /// </summary>
    internal static class DependencyLoader
    {
        private const string ImageSharpResource = "BabepediaEnricher.SixLabors.ImageSharp.dll";

        private static Assembly _imageSharp;

        [System.Runtime.CompilerServices.ModuleInitializer]
        internal static void Init()
        {
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;
        }

        private static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            string simpleName;
            try
            {
                simpleName = new AssemblyName(args.Name).Name;
            }
            catch (Exception)
            {
                return null;
            }

            if (!string.Equals(simpleName, "SixLabors.ImageSharp", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (_imageSharp != null) return _imageSharp;

            try
            {
                var assembly = typeof(DependencyLoader).Assembly;
                using (var stream = assembly.GetManifestResourceStream(ImageSharpResource))
                {
                    if (stream == null) return null;

                    using (var buffer = new MemoryStream())
                    {
                        stream.CopyTo(buffer);
                        var loaded = Assembly.Load(buffer.ToArray());
                        Interlocked.CompareExchange(ref _imageSharp, loaded, null);
                        return _imageSharp;
                    }
                }
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
