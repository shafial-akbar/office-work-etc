using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ETCGatewayAPI.Controllers
{
    [AllowAnonymous]
    public class HomeController : Controller
    {
        [HttpGet("/")]
        public IActionResult Index([FromServices] IWebHostEnvironment env)
        {
            var filePath = Path.Combine(env.ContentRootPath, "Views", "Home", "Index.cshtml");
            if (!System.IO.File.Exists(filePath))
            {
                return NotFound($"Index file not found at: {filePath}");
            }

            var html = System.IO.File.ReadAllText(filePath);
            var docStart = html.IndexOf("<!DOCTYPE", StringComparison.OrdinalIgnoreCase);
            if (docStart > 0)
            {
                html = html.Substring(docStart);
            }

            return Content(html, "text/html; charset=utf-8");
        }
    }
}