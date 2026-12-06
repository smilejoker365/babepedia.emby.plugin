using System.Collections.Generic;

namespace BabepediaEnricher.Models
{
    public sealed class ProfileField
    {
        public string Label { get; set; }
        public string Value { get; set; }
    }

    public sealed class ProfileSection
    {
        public string Title { get; set; }
        public List<ProfileField> Fields { get; } = new List<ProfileField>();
    }

    public sealed class BabeProfile
    {
        public string Name { get; set; }
        public string Slug { get; set; }
        public string PortraitUrl { get; set; }
        public List<ProfileSection> Sections { get; } = new List<ProfileSection>();
    }

    public sealed class PersonResult
    {
        public string Name { get; set; }
        public string Status { get; set; }
        public string Reason { get; set; }
    }
}
