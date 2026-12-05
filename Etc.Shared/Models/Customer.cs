using System;
using System.ComponentModel.DataAnnotations.Schema;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Etc.Shared.Helpers;

namespace Etc.Shared.Models
{
    public class Customer
    {
        [Key]
        [Column("Id")]
        public Guid Id { get; set; }
        public string CustomerId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string? Email { get; set; }
        public DateTime? DateOfBirth { get; set; }
        public string? FatherName { get; set; }
        public string? MotherName { get; set; }
        public DateTime RegistrationDate { get; set; } = DateTimeHelper.BdNow;
        public string Status { get; set; } = "Active";
        public DateTime CreatedAt { get; set; } = DateTimeHelper.BdNow;
        public DateTime UpdatedAt { get; set; } = DateTimeHelper.BdNow;

        // Fixed: Collection Initialized
        [JsonIgnore]
        public ICollection<Wallet> Wallets { get; set; } = new List<Wallet>();
    }    
}