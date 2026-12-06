using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ETCGatewayAPI.Controllers // EtcMwApi-এর ক্ষেত্রে EtcMwApi.Controllers রাখুন
{
    [AllowAnonymous]
    [ApiExplorerSettings(IgnoreApi = true)]
    public class HomeController : Controller
    {
        [HttpGet("/")]
        public IActionResult Index()
        {
            var assembly = Assembly.GetExecutingAssembly();
            var resourceName = assembly.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("Views.Home.Index.cshtml", StringComparison.OrdinalIgnoreCase));

            if (resourceName == null)
            {
                return NotFound("Embedded Index.cshtml resource not found.");
            }

            using var stream = assembly.GetManifestResourceStream(resourceName)!;
            using var reader = new StreamReader(stream);
            var html = reader.ReadToEnd();

            var docStart = html.IndexOf("<!DOCTYPE", StringComparison.OrdinalIgnoreCase);
            if (docStart > 0)
            {
                html = html.Substring(docStart);
            }

            return Content(html, "text/html; charset=utf-8");
        }
    }
}