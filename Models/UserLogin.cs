using System.ComponentModel.DataAnnotations;

public class UserLogin
    {
        [Required(AllowEmptyStrings = false, ErrorMessage = "Username is Required")]
        [EmailAddress]
        public string? Username { get; set; }
        [Required(AllowEmptyStrings = false, ErrorMessage = "Password is Required")]
        public string? Password { get; set; }
    }