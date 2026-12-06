using System;
using MediaBrowser.Common;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;

namespace BabepediaEnricher
{
    public class Plugin : BasePluginSimpleUI<PluginConfiguration>
    {
        public static Plugin Instance { get; private set; }

        public Plugin(IApplicationHost applicationHost)
            : base(applicationHost)
        {
            Instance = this;
        }

        public override string Name => "Babepedia Enricher";

        public override Guid Id => Guid.Parse("7a3f2c11-2f6d-4a51-9c8e-1b5f0a6d9e42");

        public PluginConfiguration Configuration => this.GetOptions();
    }
}
