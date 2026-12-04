using System;
using System.Collections.Generic;

namespace EasyHMSAPI.Application.ResponseModels.CommandResponseModels
{
    public class HrRosterResponseModel
    {
        public bool Success { get; set; }
        public string? Message { get; set; }
        public Guid? Id { get; set; }
        /// <summary>Duties created or changed.</summary>
        public int Count { get; set; }
        /// <summary>Saved, but worth a second look (e.g. less than the minimum rest between shifts).</summary>
        public List<string> Warnings { get; set; } = new();
        public bool Forbidden { get; set; }
        public bool NotFound { get; set; }
    }
}
