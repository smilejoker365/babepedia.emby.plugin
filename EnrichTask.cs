using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BabepediaEnricher.Services;
using MediaBrowser.Common;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;

namespace BabepediaEnricher
{
    public class EnrichTask : IScheduledTask
    {
        private readonly ILibraryManager _library;
        private readonly IProviderManager _providers;
        private readonly ILogManager _logs;
        private readonly IApplicationHost _host;

        public EnrichTask(ILibraryManager library, IProviderManager providers, ILogManager logs, IApplicationHost host)
        {
            _library = library;
            _providers = providers;
            _logs = logs;
            _host = host;
        }

        public string Name => "Babepedia 演员资料补全";

        public string Key => "BabepediaEnricher";

        public string Description => "从 babepedia 抓取演员头像与资料，翻译成中文写回 Emby";

        public string Category => "Library";

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new TaskTriggerInfo[0];

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            var enricher = new Enricher(_library, _providers, Services.Enricher.ResolveDirectoryService(_host), _logs);
            await enricher.RunAsync(null, progress, cancellationToken).ConfigureAwait(false);
        }
    }
}
