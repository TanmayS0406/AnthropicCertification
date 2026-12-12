using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using AnthopicCertification.UI.Models;

namespace AnthopicCertification.UI.Controllers;

/// <summary>Only the error page is left; the landing page is the LLM chat (<see cref="LlmController"/>).</summary>
public class HomeController : Controller
{
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error()
    {
        return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
    }
}
