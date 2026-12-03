# GitHub Traffic Widget

A Windows .NET 8 WinForms desktop widget for monitoring GitHub repository traffic. Open GitHubTraffic.csproj in Visual Studio with the .NET desktop development workload, or run `dotnet run --project GitHubTraffic.csproj` on Windows with the .NET 8 SDK. NuGet restore is required for Windows DPAPI support.

![Sample Screenshot](Screenie.png)

## Setup
1. Visit https://github.com/settings/personal-access-tokens/new and create a fine-grained personal access token. Select your repositories and grant repository Administration: Read-only. You need write access to the repositories to see traffic. Organization approval may be necessary.
2. Paste the token into Settings. It is encrypted using Windows DPAPI for your current Windows account. The program never asks for your GitHub password or browser cookies.
3. Add repositories using owner/repository, repository URLs, or Insights traffic URLs. Refresh runs immediately for new repositories and every 12 hours by default while the program is running. Close hides to the notification area; use Exit from the tray to stop collection. No automatic Windows startup is installed.
4. Double-click a row to open the graph. Choose daily unique counts or rolling 14-day snapshots, and select a date range. Daily points are backfilled from GitHub's available history. Missing dates are not assumed to be zero. Daily uniques cannot be summed to determine unique people across a period.

Data lives in `%LOCALAPPDATA%\GitHubTraffic\traffic.json`. Failed requests preserve previously captured values and retry after 15 minutes. Select a red row to see its error. Removing a repository deletes its local history. Back up the JSON if needed; the encrypted token cannot normally be moved to another Windows user account.

API reference: https://docs.github.com/en/rest/metrics/traffic
