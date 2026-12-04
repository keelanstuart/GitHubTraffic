using System.Net.Http.Headers;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using System.Drawing.Drawing2D;
using System.Text.RegularExpressions;

namespace GitHubTraffic;

static class Program
{
	[STAThread] static void Main() { ApplicationConfiguration.Initialize(); Application.Run(new MainForm()); }
}

public record Day(DateTime Date, int? Views, int? Clones,
	int? TotalViews = null, int? TotalClones = null);

public record TrafficCount(int Count, int Unique);

public record Snapshot(DateTimeOffset Time, int Views, int Clones);

public class Repo
{
	public string Name { get; set; } = "";
	public List<Day> Days { get; set; } = new();
	public Snapshot? Latest { get; set; }
	public Snapshot? Previous { get; set; }
	public bool? HasOpenPullRequest { get; set; }
	// Read legacy snapshots once, then omit them from subsequent saves.
	[System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
	public List<Snapshot>? Samples { get; set; }
}

public class Settings
{
	public List<Repo> Repos { get; set; } = new();
	public int Hours { get; set; } = 12;
	public bool TopMost { get; set; }
	public int OpacityPercent { get; set; } = 100;
	public string Secret { get; set; } = "";
}
static class Store
{
	static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GitHubTraffic");

	static readonly string FileName = Path.Combine(Folder, "traffic.json");

	public static Settings Load()
	{
		var s = File.Exists(FileName) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(FileName)) ?? new() : new();
		foreach (var r in s.Repos)
		{
			r.Latest ??= r.Samples?.OrderBy(x => x.Time).LastOrDefault();
			r.Previous ??= r.Samples?.Where(x => r.Latest != null && x.Time < r.Latest.Time).OrderBy(x => x.Time).LastOrDefault();
			r.Samples = null;
		}
		return s;
	}

	public static void Save(Settings s) { Directory.CreateDirectory(Folder); File.WriteAllText(FileName + ".tmp", JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true })); File.Move(FileName + ".tmp", FileName, true); }

	public static string Protect(string s) => Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(s), null, DataProtectionScope.CurrentUser));

	public static string Token(Settings s) => string.IsNullOrEmpty(s.Secret) ? "" : Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(s.Secret), null, DataProtectionScope.CurrentUser));
}

static class GitHub
{
	static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };

	public static string Parse(string input)
	{
		input = input.Trim().TrimEnd('/');
		if (Uri.TryCreate(input, UriKind.Absolute, out var u))
		{
			if (u.Scheme != "https" || u.Host != "github.com") throw new ArgumentException("Use a github.com HTTPS URL.");
			input = u.AbsolutePath.Trim('/');
		}
		var p = input.Split('/');
		if (p.Length < 2 ||
			!Regex.IsMatch(p[0], "^[A-Za-z0-9-]+$") ||
			!Regex.IsMatch(p[1], "^[A-Za-z0-9_.-]+$") ||
			p[1] is "." or "..")
			throw new ArgumentException("Enter owner/repository or its GitHub URL.");

		return p[0] + "/" + p[1];
	}

	public static async Task<(int Unique, Dictionary<DateTime, TrafficCount> Days)> Get(string repo, string kind, string token)
	{
		var name = Parse(repo);

		using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{name}/traffic/{kind}?per=day");
		req.Headers.UserAgent.ParseAdd("GitHubTrafficWidget/1.0");
		req.Headers.Accept.ParseAdd("application/vnd.github+json");
		req.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
		req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

		using var response = await Client.SendAsync(req);
		if (!response.IsSuccessStatusCode)
			throw new HttpRequestException($"GitHub returned {(int)response.StatusCode} ({response.ReasonPhrase}) for {kind}.");

		using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
		var root = doc.RootElement;

		return (root.GetProperty("uniques").GetInt32(), root.GetProperty(kind).EnumerateArray().ToDictionary(x => x.GetProperty("timestamp").GetDateTimeOffset().UtcDateTime.Date, x => new TrafficCount(x.GetProperty("count").GetInt32(), x.GetProperty("uniques").GetInt32())));
	}
	public static async Task<bool> HasOpenPullRequest(string repo, string token)
	{
		using var req = new HttpRequestMessage(HttpMethod.Get,
			$"https://api.github.com/repos/{Parse(repo)}/pulls?state=open&per_page=1");
		req.Headers.UserAgent.ParseAdd("GitHubTrafficWidget/1.0");
		req.Headers.Accept.ParseAdd("application/vnd.github+json");
		req.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
		req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
		using var response = await Client.SendAsync(req);
		if (!response.IsSuccessStatusCode)
			throw new HttpRequestException($"PR check: {(int)response.StatusCode} ({response.ReasonPhrase}).");
		using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
		return doc.RootElement.GetArrayLength() != 0;
	}

}

// Fit columns against the available window area, not the fluctuating client
// width of the native scrollbars. Only vertical scrolling is needed here.
sealed class TrafficListView : ListView
{
	const int SB_HORZ = 0;
	const int GWL_STYLE = -16;
	const int WS_HSCROLL = 0x00100000;
	const int LVM_GETHEADER = 0x101F;
	const int WM_HSCROLL = 0x0114;
	bool fitting, hiding;
	HeaderTail? headerTail;
	readonly ToolTip rowTip = new() { ShowAlways = true };
	readonly System.Windows.Forms.Timer hoverTimer = new() { Interval = 500 };
	ListViewItem? hoverItem;
	string? hoverText;

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	static extern bool ShowScrollBar(IntPtr hwnd, int bar, bool show);
	[System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
	static extern int GetWindowLong(IntPtr hwnd, int index);
	[System.Runtime.InteropServices.DllImport("user32.dll")]
	static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
	[System.Runtime.InteropServices.DllImport("user32.dll")]
	static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
	[System.Runtime.InteropServices.DllImport("user32.dll")]
	static extern bool GetClientRect(IntPtr hwnd, out NativeRect rect);
	[System.Runtime.InteropServices.DllImport("user32.dll")]
	static extern int GetSystemMetricsForDpi(int index, uint dpi);
	[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
	struct NativeRect { public int Left, Top, Right, Bottom; }

	public TrafficListView()
	{
		DoubleBuffered = true;
		hoverTimer.Tick += (_, _) =>
		{
			hoverTimer.Stop();
			var point = PointToClient(Cursor.Position);
			if (!ClientRectangle.Contains(point) || HitTest(point).Item != hoverItem ||
				string.IsNullOrEmpty(hoverItem?.ToolTipText)) return;
			rowTip.Show(hoverItem.ToolTipText, this, point.X + 12, point.Y + 20, 12000);
		};
		// The columns are controlled by the layout, not by header dragging.
		ColumnWidthChanging += (_, e) =>
		{
			if (!fitting) { e.NewWidth = Columns[e.ColumnIndex].Width; e.Cancel = true; }
		};
	}

	protected override void OnHandleCreated(EventArgs e)
	{
		base.OnHandleCreated(e);
		var header = SendMessage(Handle, LVM_GETHEADER, IntPtr.Zero, IntPtr.Zero);
		if (header != IntPtr.Zero)
			headerTail = new HeaderTail(this, header);
	}

	protected override void OnHandleDestroyed(EventArgs e)
	{
		ResetRowTip();
		headerTail?.ReleaseHandle();
		headerTail = null;
		base.OnHandleDestroyed(e);
	}

	public void ResetRowTip()
	{
		hoverTimer.Stop();
		if (IsHandleCreated) rowTip.Hide(this);
		hoverItem = null;
		hoverText = null;
	}

	protected override void OnMouseMove(MouseEventArgs e)
	{
		base.OnMouseMove(e);
		var item = HitTest(e.Location).Item;
		if (item == hoverItem && item?.ToolTipText == hoverText) return;
		ResetRowTip();
		hoverItem = item;
		hoverText = item?.ToolTipText;
		if (!string.IsNullOrEmpty(hoverText) && e.Button == MouseButtons.None)
			hoverTimer.Start();
	}

	protected override void OnMouseLeave(EventArgs e) { ResetRowTip(); base.OnMouseLeave(e); }
	protected override void OnMouseDown(MouseEventArgs e) { ResetRowTip(); base.OnMouseDown(e); }
	protected override void OnMouseWheel(MouseEventArgs e) { ResetRowTip(); base.OnMouseWheel(e); }

	protected override void Dispose(bool disposing)
	{
		if (disposing) ResetRowTip();
		base.Dispose(disposing);
		if (disposing) { hoverTimer.Dispose(); rowTip.Dispose(); }
	}

	// The native header paints its unused trailing area with the system
	// theme, even when all the actual column headers are owner-drawn.
	sealed class HeaderTail : NativeWindow
	{
		readonly TrafficListView owner;
		public HeaderTail(TrafficListView owner, IntPtr handle)
		{
			this.owner = owner;
			AssignHandle(handle);
		}
		protected override void WndProc(ref Message m)
		{
			base.WndProc(ref m);
			if (m.Msg != 0x000F || Handle == IntPtr.Zero ||
				!GetClientRect(Handle, out var rect)) return;
			int right = owner.Columns.Cast<ColumnHeader>().Sum(c => c.Width);
			if (right >= rect.Right) return;
			using var g = Graphics.FromHwnd(Handle);
			using var brush = new SolidBrush(Dark.Surface);
			g.FillRectangle(brush, right, 0, rect.Right - right, rect.Bottom);
		}
	}

	protected override void SetBoundsCore(int x, int y, int width, int height, BoundsSpecified specified)
	{
		bool resized = width != Width || height != Height;

		if (IsHandleCreated && (width < Width || height < Height))
			FitColumns(Math.Min(width, Width), Math.Min(height, Height));

		base.SetBoundsCore(x, y, width, height, specified);

		if (IsHandleCreated && resized)
		{
			FitColumns();
			Invalidate(true);
		}
	}

	public void FitColumns() => FitColumns(Width, Height);

	void FitColumns(int width, int height)
	{
		if (fitting || hiding || !IsHandleCreated || Columns.Count != 3 || width < 4)
			return;

		// This control is borderless. Use the actual header and row heights
		// to predict vertical overflow independently of scrollbar visibility.
		int headerHeight = 0;
		var header = SendMessage(Handle, LVM_GETHEADER, IntPtr.Zero, IntPtr.Zero);
		if (header != IntPtr.Zero && GetWindowRect(header, out var rect))
			headerHeight = rect.Bottom - rect.Top;
		int rowHeight = Items.Count == 0 ? 0 : GetItemRect(0).Height;
		bool vertical = (long)rowHeight * Items.Count > Math.Max(0, height - headerHeight);
		if (vertical)
		{
			int scrollbarWidth = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)
				? GetSystemMetricsForDpi(2, (uint)DeviceDpi) // SM_CXVSCROLL
				: SystemInformation.VerticalScrollBarWidth;
			width -= scrollbarWidth;
		}

		width = Math.Max(3, width - 2);
		int metric = Math.Min(110, Math.Max(1, width / 4));
		int[] target = { width - 2 * metric, metric, metric };
		fitting = true;
		try
		{
			for (int i = 0; i < target.Length; ++i)
				if (Columns[i].Width > target[i]) Columns[i].Width = target[i];
			for (int i = 0; i < target.Length; ++i)
				if (Columns[i].Width < target[i]) Columns[i].Width = target[i];
		}
		finally { fitting = false; }
		HideHorizontalBar();
	}

	void HideHorizontalBar()
	{
		if (hiding || !IsHandleCreated || (GetWindowLong(Handle, GWL_STYLE) & WS_HSCROLL) == 0)
			return;
		hiding = true;
		try { ShowScrollBar(Handle, SB_HORZ, false); }
		finally { hiding = false; }
	}

	protected override void WndProc(ref Message m)
	{
		const int WM_SIZE = 0x0005;
		const int WM_WINDOWPOSCHANGED = 0x0047;
		const int WM_VSCROLL = 0x0115;

		if (m.Msg == WM_HSCROLL)
		{
			m.Result = IntPtr.Zero;
			return;
		}

		if (m.Msg == WM_VSCROLL)
			ResetRowTip();

		base.WndProc(ref m);

		if (!fitting && !hiding &&
			(m.Msg == WM_SIZE ||
			 m.Msg == WM_WINDOWPOSCHANGED))
		{
			HideHorizontalBar();
		}
	}
}

class MainForm : Form
{
	readonly Settings settings;

	readonly TrafficListView list = new()
	{
		Dock = DockStyle.Fill,
		View = View.Details,
		FullRowSelect = true,
		MultiSelect = false,
		HideSelection = false,
		BorderStyle = BorderStyle.None,
		ShowItemToolTips = false
	};

	readonly System.Windows.Forms.Timer timer = new()
	{
		Interval = 60000
	};

	readonly NotifyIcon tray = new()
	{
		Text = "GitHub Traffic",
		Visible = true
	};

	readonly TableLayoutPanel listHost = new() { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty, Padding = Padding.Empty };
	readonly Panel buttonArea = new() { Dock = DockStyle.Fill, Margin = Padding.Empty };
	readonly GlyphButton addButton = new("➕", "Add repository");
	readonly GlyphButton settingsButton = new("⚙", "Settings");
	readonly ToolTip tips = new();
	readonly Dictionary<string, string> prErrors = new(StringComparer.OrdinalIgnoreCase);

	readonly Dictionary<string, string> errors = new(StringComparer.OrdinalIgnoreCase);

	bool busy, exiting, configuring;
	string? authenticationError;

	DateTimeOffset nextRetry = DateTimeOffset.MinValue;

	public MainForm()
	{
		try
		{
			settings = Store.Load();
		}
		catch (Exception e)
		{
			MessageBox.Show("Cannot load traffic history: " + e.Message); settings = new();
		}

		Text = "GitHub Traffic";
		Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
		tray.Icon = Icon;
		Size = new(430, 280);
		MinimumSize = new(340, 200);
		Font = new("Segoe UI", 9);
		TopMost = settings.TopMost;
		Opacity = Math.Clamp(settings.OpacityPercent, 30, 100) / 100.0;

		list.Columns.Add("Repository", 180);
		list.Columns.Add("Unique views", 95);
		list.Columns.Add("Unique clones", 105);
		// The buttons are siblings above the native ListView, with a reserved
		// bottom strip so no row or scrollbar can be obscured.
		listHost.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
		listHost.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
		listHost.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
		list.Margin = Padding.Empty;
		listHost.Controls.Add(list, 0, 0);
		listHost.Controls.Add(buttonArea, 0, 1);
		buttonArea.Controls.Add(addButton);
		buttonArea.Controls.Add(settingsButton);
		Controls.Add(listHost);
		addButton.Click += async (_, _) => await Add();
		settingsButton.Click += (_, _) => Configure();
		tips.SetToolTip(addButton, "Add repository");
		tips.SetToolTip(settingsButton, "Settings");
		buttonArea.Resize += (_, _) => PositionButtons();
		list.HandleCreated += (_, _) => FitColumns();
		PositionButtons();

		var context = new ContextMenuStrip();
		var refresh = context.Items.Add("Refresh", null, async (_, _) => await RefreshTraffic(true, Selected));
		var refreshAll = context.Items.Add("Refresh all", null, async (_, _) => await RefreshTraffic(true));
		context.Items.Add(new ToolStripSeparator());
		var navigate = context.Items.Add("Navigate to…", null, (_, _) => Navigate(false));
		var pulls = context.Items.Add("View pull requests…", null, (_, _) => Navigate(true));
		var graph = context.Items.Add("Graph", null, (_, _) => Graph());
		context.Items.Add(new ToolStripSeparator());
		var remove = context.Items.Add("Delete", null, (_, _) => Remove());
		context.Opening += (_, _) =>
		{
			bool selected = Selected != null;
			refresh.Enabled = selected && !busy && !configuring;
			refreshAll.Enabled = !busy && !configuring;
			navigate.Enabled = pulls.Enabled = graph.Enabled = selected;
			remove.Enabled = selected && !busy && !configuring;
		};
		list.MouseDown += (_, e) =>
		{
			if (e.Button != MouseButtons.Right) return;
			var hit = list.HitTest(e.Location).Item;
			foreach (ListViewItem item in list.Items) item.Selected = item == hit;
			if (hit != null) hit.Focused = true;
		};
		list.ContextMenuStrip = context;
		Dark.Apply(context);
		list.OwnerDraw = true;
		list.DrawColumnHeader += (_, e) =>
		{
			using var brush = new SolidBrush(Dark.Surface);
			e.Graphics.FillRectangle(brush, e.Bounds);
			TextRenderer.DrawText(e.Graphics, e.Header!.Text, list.Font,
				Rectangle.Inflate(e.Bounds, -5, 0), Dark.Text,
				TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
			using var pen = new Pen(Dark.Border);
			e.Graphics.DrawLine(pen, e.Bounds.Right - 1, e.Bounds.Top, e.Bounds.Right - 1, e.Bounds.Bottom);
		};
		list.DrawItem += (_, e) => { }; // Details rows are painted per subitem.
		list.DrawSubItem += (_, e) =>
		{
			var sub = e.SubItem!;
			var background = sub.BackColor;
			if (e.Item!.Selected && background == Dark.Background)
				background = Dark.Selection;
			using var brush = new SolidBrush(background);
			e.Graphics.FillRectangle(brush, e.Bounds);
			TextRenderer.DrawText(e.Graphics, sub.Text, list.Font,
				Rectangle.Inflate(e.Bounds, -5, 0), sub.ForeColor,
				TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
				(e.ColumnIndex == 0 ? TextFormatFlags.Left : TextFormatFlags.Right));
			if (e.Item.Selected)
			{
				using var pen = new Pen(Dark.SelectionEdge);
				e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Top, e.Bounds.Right, e.Bounds.Top);
				e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
			}
		};
		list.DoubleClick += (_, _) => Graph();

		var menu = new ContextMenuStrip();
		menu.Items.Add("Open", null, (_, _) => Restore());
		menu.Items.Add("Refresh", null, async (_, _) => await RefreshTraffic(true));
		menu.Items.Add("Exit", null, (_, _) => { exiting = true; Close(); });

		Dark.Apply(menu);
		Dark.Apply(this);
		tray.ContextMenuStrip = menu; tray.DoubleClick += (_, _) => Restore();

		timer.Tick += async (_, _) => await RefreshTraffic(false);

		Shown += async (_, _) =>
		{
			UpdateList();
			if (string.IsNullOrEmpty(settings.Secret))
				Configure();
			timer.Start();
			await RefreshTraffic(false);
		};

		FormClosing += (_, e) =>
		{
			if (!exiting && e.CloseReason == CloseReason.UserClosing)
			{
				e.Cancel = true;
				Hide();
			}
			else
			{
				timer.Stop();
				tray.Dispose();
				tips.Dispose();
				context.Dispose();
				menu.Dispose();
			}
		};
	}

	void PositionButtons()
	{
		settingsButton.Location = new Point(Math.Max(0, buttonArea.ClientSize.Width - settingsButton.Width - 8), Math.Max(0, (buttonArea.ClientSize.Height - settingsButton.Height) / 2));
		addButton.Location = new Point(Math.Max(0, settingsButton.Left - addButton.Width - 8), Math.Max(0, (buttonArea.ClientSize.Height - addButton.Height) / 2));
	}

	void FitColumns() => list.FitColumns();

	void Navigate(bool pulls)
	{
		if (Selected is not Repo r) return;
		try
		{
			System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
				"https://github.com/" + GitHub.Parse(r.Name) + (pulls ? "/pulls" : ""))
			{ UseShellExecute = true });
		}
		catch (Exception e) { MessageBox.Show(this, e.Message, Text); }
	}

	void Restore()
	{
		Show();
		WindowState = FormWindowState.Normal;
		Activate();
	}

	Repo? Selected => list.SelectedItems.Count == 0 ? null : list.SelectedItems[0].Tag as Repo;

	void Save()
	{
		try
		{
			Store.Save(settings);
		}
		catch (Exception e)
		{
			MessageBox.Show("Could not save: " + e.Message);
		}
	}

	void UpdateList()
	{
		var selected = Selected;
		list.ResetRowTip();
		list.BeginUpdate();
		list.Items.Clear();

		foreach (var r in settings.Repos)
		{
			var s = r.Latest;
			var item = new ListViewItem(r.Name) { Tag = r, UseItemStyleForSubItems = false, BackColor = Dark.Background, ForeColor = Dark.Text };

			void AddMetric(int? current, int? previous)
			{
				var cell = item.SubItems.Add(current?.ToString("N0") ?? "—");
				cell.ForeColor = Dark.Text;
				cell.BackColor = current.HasValue && previous.HasValue
					? current.Value > previous.Value ? Dark.Increase
					: current.Value < previous.Value ? Dark.Decrease : Dark.Background
					: Dark.Background;
			}
			AddMetric(s?.Views, r.Previous?.Views);
			AddMetric(s?.Clones, r.Previous?.Clones);

			if (errors.ContainsKey(r.Name))
				item.ForeColor = Dark.Error;
			else if (r.HasOpenPullRequest == true)
				item.ForeColor = Dark.Pending;

			list.Items.Add(item);
			if (r == selected)
				item.Selected = true;
		}

		FitColumns();
		list.EndUpdate();
		FitColumns();
		UpdateToolTips();
	}

	void UpdateToolTips()
	{
		foreach (ListViewItem item in list.Items)
		{
			if (item.Tag is not Repo r)
				continue;

			var lines = new List<string>
			{
				r.Name,
				"Last traffic update: " + (r.Latest is Snapshot s ? s.Time.LocalDateTime.ToString("g") : "Never"),
				"Open PR waiting: " + (r.HasOpenPullRequest switch { true => "Yes", false => "No", null => "Unknown" })
			};

			if (busy)
				lines.Add("Refresh in progress…");

			if (authenticationError != null)
				lines.Add(authenticationError);

			if (errors.TryGetValue(r.Name, out var error))
				lines.Add("Traffic: " + error);

			if (prErrors.TryGetValue(r.Name, out var prError))
				lines.Add("PR check failed (last known state retained): " + prError);

			item.ToolTipText = string.Join(Environment.NewLine, lines);
		}
		tips.SetToolTip(settingsButton, authenticationError ?? "Settings");
	}

	async Task Add()
	{
		if (busy)
			return;

		var value = Prompt.Ask(this, "Add repository", "Repository URL or owner/repository", "");
		if (value == null)
			return;

		try
		{
			var name = GitHub.Parse(value);
			if (!settings.Repos.Any(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
			{
				settings.Repos.Add(new Repo { Name = name });
				Save();
				UpdateList();
				await RefreshTraffic(false);
			}
		}
		catch (Exception e)
		{
			MessageBox.Show(e.Message);
		}
	}

	void Remove()
	{
		if (busy || Selected is not Repo r)
			return;

		if (MessageBox.Show($"Remove {r.Name} and its saved history?", Text, MessageBoxButtons.YesNo) != DialogResult.Yes)
			return;

		settings.Repos.Remove(r);
		errors.Remove(r.Name);
		prErrors.Remove(r.Name);

		Save();

		UpdateList();
	}

	void Configure()
	{
		if (busy || configuring)
			return;

		using var f = new Form
		{
			Text = "Settings",
			ClientSize = new(400, 250),
			StartPosition = FormStartPosition.CenterParent,
			FormBorderStyle = FormBorderStyle.FixedDialog,
			MaximizeBox = false,
			MinimizeBox = false,
			ShowInTaskbar = false,
			TopMost = TopMost
		};

		string tokenStatus;

		try
		{
			tokenStatus = string.IsNullOrEmpty(Store.Token(settings))
				? "No token saved" : "Token saved (Windows-encrypted)";
		}
		catch (CryptographicException)
		{
			tokenStatus = "Saved token cannot be decrypted; enter a replacement.";
		}
		catch (FormatException)
		{
			tokenStatus = "Saved token is invalid; enter a replacement.";
		}

		var token = new TextBox
		{
			Left = 12,
			Top = 32,
			Width = 375,
			UseSystemPasswordChar = true,
			PlaceholderText = "Leave blank to retain saved token"
		};

		var saved = new Label
		{
			Left = 12,
			Top = 60,
			Width = 375,
			Height = 22,
			Text = tokenStatus
		};

		var forget = new CheckBox
		{
			Left = 12,
			Top = 84,
			Width = 375,
			Text = "Forget saved token on Save",
			Enabled = !string.IsNullOrEmpty(settings.Secret)
		};

		forget.CheckedChanged += (_, _) =>
		{
			token.Enabled = !forget.Checked;
			if (forget.Checked)
				token.Clear();
		};

		var hours = new NumericUpDown
		{
			Left = 145,
			Top = 113,
			Width = 85,
			Minimum = 1,
			Maximum = 168,
			Value = Math.Clamp(settings.Hours, 1, 168)
		};

		var top = new CheckBox
		{
			Left = 12,
			Top = 138,
			Width = 250,
			Text = "Always on top",
			Checked = settings.TopMost
		};

		var opacity = new NumericUpDown
		{
			Left = 145,
			Top = 168,
			Width = 85,
			Minimum = 30,
			Maximum = 100,
			Increment = 5,
			Value = Math.Clamp(settings.OpacityPercent, 30, 100)
		};

		var ok = new Button
		{
			Text = "Save",
			Left = 225,
			Top = 210,
			DialogResult = DialogResult.OK
		};

		var cancel = new Button
		{
			Text = "Cancel",
			Left = 310,
			Top = 210,
			DialogResult = DialogResult.Cancel
		};

		f.Controls.AddRange(new Control[]
		{
			new Label { Left = 12, Top = 10, Width = 375, Text = "GitHub token" },
			token, saved, forget,
			new Label { Left = 12, Top = 114, Width = 120, Text = "Refresh hours" }, hours, top,
			new Label { Left = 12, Top = 170, Width = 110, Text = "Opacity (%)" }, opacity,
			ok, cancel
		});
		f.AcceptButton = ok;
		f.CancelButton = cancel;

		// Preview only the main window; the owned modal stays fully opaque.
		double originalOpacity = Opacity;
		opacity.ValueChanged += (_, _) => Opacity = (double)opacity.Value / 100.0;
		f.Shown += (_, _) => { f.BringToFront(); f.Activate(); };
		Dark.Apply(f);
		configuring = true;
		bool accepted = false;
		try
		{
			if (f.ShowDialog(this) != DialogResult.OK)
				return;

			if (forget.Checked)
				settings.Secret = "";
			else if (!string.IsNullOrWhiteSpace(token.Text))
				settings.Secret = Store.Protect(token.Text.Trim());

			settings.Hours = (int)hours.Value;
			TopMost = settings.TopMost = top.Checked;
			settings.OpacityPercent = (int)opacity.Value;
			Opacity = settings.OpacityPercent / 100.0;
			accepted = true;

			Save();
			nextRetry = DateTimeOffset.MinValue;
		}
		finally
		{
			configuring = false;
			if (!accepted) Opacity = originalOpacity;
		}

		_ = RefreshTraffic(true);
	}

	async Task RefreshTraffic(bool force, Repo? only = null)
	{
		if (busy || configuring || (!force && DateTimeOffset.UtcNow < nextRetry))
			return;

		string token;
		try
		{
			token = Store.Token(settings);
		}
		catch
		{
			authenticationError = "Token cannot be decrypted. Replace it in Settings.";
			UpdateToolTips();
			return;
		}

		if (token.Length == 0)
		{
			authenticationError = "Set a GitHub token in Settings.";
			UpdateToolTips();
			return;
		}

		authenticationError = null;
		UpdateToolTips();
		var due = settings.Repos.Where(r => (only == null || r == only) && (force || r.Latest == null || DateTimeOffset.UtcNow - r.Latest.Time >= TimeSpan.FromHours(settings.Hours))).ToArray();
		if (due.Length == 0)
			return;

		busy = true;
		UpdateToolTips();
		try
		{
			foreach (var r in due)
			{
				try
				{
					var v = await GitHub.Get(r.Name, "views", token);
					var c = await GitHub.Get(r.Name, "clones", token);
					var days = r.Days.ToDictionary(d => d.Date.Date);
					// Upsert daily counts; never add a refreshed count to an old count.
					// Missing dates are not assumed to be zero.
					foreach (var date in v.Days.Keys.Union(c.Days.Keys))
					{
						days.TryGetValue(date, out var old);
						v.Days.TryGetValue(date, out var views);
						c.Days.TryGetValue(date, out var clones);
						days[date] = new Day(date, views?.Unique ?? old?.Views,
							clones?.Unique ?? old?.Clones, views?.Count ?? old?.TotalViews,
							clones?.Count ?? old?.TotalClones);
					}
					r.Days = days.Values.OrderBy(d => d.Date).ToList();
					r.Previous = r.Latest;
					r.Latest = new Snapshot(DateTimeOffset.UtcNow, v.Unique, c.Unique);
					errors.Remove(r.Name);
					Save();
				}
				catch (Exception e) { errors[r.Name] = e.Message; nextRetry = DateTimeOffset.UtcNow.AddMinutes(15); }
				try
				{
					r.HasOpenPullRequest = await GitHub.HasOpenPullRequest(r.Name, token);
					prErrors.Remove(r.Name);
					Save();
				}
				catch (Exception e) { prErrors[r.Name] = e.Message; }
				if (!IsDisposed) UpdateList();
			}
		}
		finally
		{
			busy = false;
			if (!IsDisposed)
				UpdateList();
		}
	}

	void Graph()
	{
		if (Selected is Repo r)
			new GraphForm(r).Show(this);
	}
}

static class Prompt
{
	public static string? Ask(IWin32Window owner, string title, string label, string value)
	{
		using var f = new Form
		{
			Text = title,
			ClientSize = new(400, 110),
			TopMost = owner is Form parent && parent.TopMost,
			ShowInTaskbar = false,
			StartPosition = FormStartPosition.CenterParent,
			FormBorderStyle = FormBorderStyle.FixedDialog,
			MaximizeBox = false,
			MinimizeBox = false
		};

		var t = new TextBox { Left = 10, Top = 30, Width = 380, Text = value };
		var ok = new Button { Text = "OK", Left = 230, Top = 70, DialogResult = DialogResult.OK };
		var cancel = new Button { Text = "Cancel", Left = 315, Top = 70, DialogResult = DialogResult.Cancel };

		f.Controls.AddRange(new Control[] { new Label { Text = label, Left = 10, Top = 8, Width = 380 }, t, ok, cancel });
		f.AcceptButton = ok;
		f.CancelButton = cancel;

		Dark.Apply(f);
		f.Shown += (_, _) => { f.BringToFront(); f.Activate(); };
		return f.ShowDialog(owner) == DialogResult.OK ? t.Text : null;
	}
}
class GraphForm : Form
{
	public GraphForm(Repo repo)
	{
		Text = repo.Name + " — Traffic";
		Size = new(680, 410);
		MinimumSize = new(420, 280);
		StartPosition = FormStartPosition.CenterParent;

		var chart = new TrafficChart(repo)
		{
			Dock = DockStyle.Fill
		};

		var bar = new ToolStrip
		{
			GripStyle = ToolStripGripStyle.Hidden
		};

		var mode = new ToolStripComboBox
		{
			DropDownStyle = ComboBoxStyle.DropDownList
		};

		mode.Items.AddRange(new object[] { "Daily uniques", "Daily totals", "Cumulative uniques", "Cumulative totals" });
		mode.SelectedIndex = 0;

		var range = new ToolStripComboBox
		{
			DropDownStyle = ComboBoxStyle.DropDownList
		};

		range.Items.AddRange(new object[] { "14 days", "30 days", "90 days", "365 days", "All history" });
		range.SelectedIndex = 4;

		bar.Items.Add(mode);
		bar.Items.Add(range);

		mode.SelectedIndexChanged += (_, _) =>
		{
			chart.Mode = mode.SelectedIndex;
			chart.Invalidate();
		};

		range.SelectedIndexChanged += (_, _) =>
		{
			chart.Range = new[] { 14, 30, 90, 365, 0 }[range.SelectedIndex];
			chart.Invalidate();
		};

		Controls.Add(chart);
		Controls.Add(bar);
		Dark.Apply(this);

		var timer = new System.Windows.Forms.Timer { Interval = 3000 };
		timer.Tick += (_, _) => chart.Invalidate();
		timer.Start();
		FormClosed += (_, _) => timer.Dispose();
	}
}

class TrafficChart : Control
{
	readonly Repo repo;

	public int Mode { get; set; }

	public int Range { get; set; }

	public TrafficChart(Repo r)
	{
		repo = r;
		DoubleBuffered = true;
		ResizeRedraw = true;
		BackColor = Dark.Background;
		ForeColor = Dark.Text;
	}

	protected override void OnPaint(PaintEventArgs e)
	{
		base.OnPaint(e);
		var g = e.Graphics;
		g.SmoothingMode = SmoothingMode.AntiAlias;

		bool totals = Mode % 2 == 1;
		bool cumulative = Mode >= 2;
		var points = repo.Days.OrderBy(d => d.Date)
			.Select(d => (d.Date, Views: (long?)(totals ? d.TotalViews : d.Views),
				Clones: (long?)(totals ? d.TotalClones : d.Clones))).ToList();

		if (Range > 0)
			points = points.Where(p => p.Date >= DateTime.UtcNow.Date.AddDays(1 - Range)).ToList();

		long viewsSum = points.Sum(p => p.Views ?? 0);
		long clonesSum = points.Sum(p => p.Clones ?? 0);
		int viewDays = points.Count(p => p.Views.HasValue);
		int cloneDays = points.Count(p => p.Clones.HasValue);
		if (cumulative)
		{
			long v = 0, c = 0;
			points = points.Select(p => (p.Date,
				Views: p.Views.HasValue ? (long?)(v += p.Views.Value) : null,
				Clones: p.Clones.HasValue ? (long?)(c += p.Clones.Value) : null)).ToList();
		}

		using var ink = new SolidBrush(ForeColor);
		using var blue = new Pen(Color.FromArgb(88, 166, 255), 2);
		using var green = new Pen(Color.FromArgb(63, 185, 117), 2);
		using var grid = new Pen(Dark.Border);

		g.DrawString($"{(totals ? "Total events" : "Daily uniques")} · Views: {viewsSum:N0} ({viewDays} days) · Clones: {clonesSum:N0} ({cloneDays} days)", Font, ink, 12, 10);
		g.DrawLine(blue, 15, 42, 36, 42);
		g.DrawString("Views", Font, ink, 42, 34);
		g.DrawLine(green, 115, 42, 136, 42);
		g.DrawString("Clones", Font, ink, 142, 34);

		if (points.Count == 0)
		{
			g.DrawString("No captured traffic for this period yet.", Font, ink, 15, 75);
			return;
		}

		var rect = new RectangleF(55, 70, Math.Max(1, Width - 80), Math.Max(1, Height - 110));
		var start = points.Min(p => p.Date);
		var end = points.Max(p => p.Date);

		if (start == end)
			end = start.AddDays(1);

		long max = Math.Max(4L, points.Max(p => Math.Max(p.Views ?? 0, p.Clones ?? 0)));
		double scale = Math.Ceiling(max / 4.0) * 4;

		for (int i = 0; i <= 4; i++)
		{
			float y = rect.Bottom - rect.Height * i / 4;
			g.DrawLine(grid, rect.Left, y, rect.Right, y);
			g.DrawString((scale * i / 4).ToString("0"), Font, ink, 3, y - 7);
		}

		using var fmt = new StringFormat
		{
			Alignment = StringAlignment.Center
		};

		for (int i = 0; i <= 3; i++)
		{
			var date = start.AddTicks((end - start).Ticks * i / 3);
			float x = rect.Left + rect.Width * i / 3;
			g.DrawString(date.ToString((end - start).TotalDays > 365 ? "MMM yyyy" : "MMM d"), Font, ink, x, rect.Bottom + 8, fmt);
		}

		void Series(Func<(DateTime Date, long? Views, long? Clones), long?> get, Pen pen)
		{
			PointF? previous = null;
			DateTime? previousDate = null;
			using var brush = new SolidBrush(pen.Color);
			foreach (var p in points)
			{
				var n = get(p);
				if (n == null)
				{
					previous = null;
					continue;
				}
				var pt = new PointF(rect.Left + (float)((p.Date - start).TotalSeconds / (end - start).TotalSeconds) * rect.Width, rect.Bottom - (float)(n.Value / scale) * rect.Height);

				if (previous is PointF old && (p.Date - previousDate!.Value).TotalDays <= 1)
					g.DrawLine(pen, old, pt);

				g.FillEllipse(brush, pt.X - 3, pt.Y - 3, 6, 6);
				previous = pt;
				previousDate = p.Date;
			}
		}

		Series(p => p.Views, blue);
		Series(p => p.Clones, green);
	}
}


// Central palette and WinForms dark styling. Native title bars use DWM where supported.
static class Dark
{
	public static readonly Color Background = Color.FromArgb(13, 17, 23);
	public static readonly Color Surface = Color.FromArgb(22, 27, 34);
	public static readonly Color Text = Color.FromArgb(230, 237, 243);
	public static readonly Color Border = Color.FromArgb(48, 54, 61);
	public static readonly Color Selection = Color.FromArgb(31, 48, 68);
	public static readonly Color SelectionEdge = Color.FromArgb(88, 166, 255);
	public static readonly Color Increase = Color.FromArgb(24, 73, 45);
	public static readonly Color Decrease = Color.FromArgb(92, 35, 43);
	public static readonly Color Pending = Color.FromArgb(227, 179, 65);
	public static readonly Color Error = Color.FromArgb(255, 123, 114);

	[System.Runtime.InteropServices.DllImport("dwmapi.dll")]
	static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

	static void Caption(Form f)
	{
		if (!OperatingSystem.IsWindows()) return;
		int enabled = 1;
		if (DwmSetWindowAttribute(f.Handle, 20, ref enabled, sizeof(int)) != 0)
			DwmSetWindowAttribute(f.Handle, 19, ref enabled, sizeof(int));
	}

	public static void Apply(Control control)
	{
		control.BackColor = Background;
		control.ForeColor = Text;
		if (control is Form f)
		{
			f.HandleCreated += (_, _) => Caption(f);
			if (f.IsHandleCreated) Caption(f);
		}
		if (control is Button b)
		{
			b.FlatStyle = FlatStyle.Flat;
			b.UseVisualStyleBackColor = false;
			b.BackColor = Surface;
			b.FlatAppearance.BorderColor = Border;
			b.FlatAppearance.MouseOverBackColor = Selection;
		}
		if (control is TextBoxBase edit)
		{
			edit.BackColor = Surface;
			edit.BorderStyle = BorderStyle.FixedSingle;
		}
		if (control is NumericUpDown number) number.BackColor = Surface;
		if (control is CheckBox check) check.FlatStyle = FlatStyle.Flat;
		if (control is ToolStrip strip)
		{
			strip.BackColor = Surface;
			strip.Renderer = new ToolStripProfessionalRenderer(new DarkColors()) { RoundedEdges = false };
			foreach (ToolStripItem item in strip.Items)
			{
				item.ForeColor = Text;
				item.BackColor = Surface;
				if (item is ToolStripComboBox combo)
				{
					combo.ComboBox.FlatStyle = FlatStyle.Flat;
					combo.ComboBox.BackColor = Surface;
					combo.ComboBox.ForeColor = Text;
				}
			}
		}
		foreach (Control child in control.Controls) Apply(child);
	}

	sealed class DarkColors : ProfessionalColorTable
	{
		public DarkColors() { UseSystemColors = false; }
		public override Color ToolStripGradientBegin => Surface;
		public override Color ToolStripGradientMiddle => Surface;
		public override Color ToolStripGradientEnd => Surface;
		public override Color ToolStripDropDownBackground => Surface;
		public override Color ImageMarginGradientBegin => Surface;
		public override Color ImageMarginGradientMiddle => Surface;
		public override Color ImageMarginGradientEnd => Surface;
		public override Color MenuBorder => Border;
		public override Color MenuItemBorder => SelectionEdge;
		public override Color MenuItemSelected => Selection;
		public override Color MenuItemSelectedGradientBegin => Selection;
		public override Color MenuItemSelectedGradientEnd => Selection;
		public override Color ButtonSelectedHighlight => Selection;
		public override Color ButtonSelectedGradientBegin => Selection;
		public override Color ButtonSelectedGradientMiddle => Selection;
		public override Color ButtonSelectedGradientEnd => Selection;
		public override Color ButtonSelectedBorder => Border;
		public override Color ButtonPressedGradientBegin => Selection;
		public override Color ButtonPressedGradientMiddle => Selection;
		public override Color ButtonPressedGradientEnd => Selection;
		public override Color ButtonPressedBorder => Border;
		public override Color ToolStripBorder => Border;
	}
}

// Circular, keyboard-accessible glyph button. Uses a real Button for activation.
sealed class GlyphButton : Button
{
	bool hover, pressed;
	Rectangle glyphrect = new Rectangle();
	public GlyphButton(string glyph, string description)
	{
		Text = glyph;
		AccessibleName = description;
		Size = new Size(34, 34);
		Font = new Font("Segoe UI Emoji", 17, FontStyle.Bold);
		FlatStyle = FlatStyle.Flat;
		FlatAppearance.BorderSize = 0;
		SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
			ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
	}
	protected override void OnSizeChanged(EventArgs e)
	{
		base.OnSizeChanged(e);
		if (Width <= 0 || Height <= 0)
			return;

		glyphrect = ClientRectangle;
		glyphrect.Offset(2, -2);

		using var path = new GraphicsPath();

		path.AddEllipse(0, 0, Width, Height);

		var previous = Region;
		Region = new Region(path);

		previous?.Dispose();
	}
	protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
	protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; pressed = false; Invalidate(); }
	protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); pressed = e.Button == MouseButtons.Left; Invalidate(); }
	protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); pressed = false; Invalidate(); }
	protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
	protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
	protected override void OnPaint(PaintEventArgs e)
	{
		var g = e.Graphics;
		g.SmoothingMode = SmoothingMode.AntiAlias;
		g.Clear(Dark.Background);
		var bounds = new RectangleF(1, 1, Width - 3, Height - 3);
		using var fill = new SolidBrush(pressed ? Dark.Border : hover ? Dark.Selection : Dark.Surface);
		using var border = new Pen(Focused || hover ? Dark.SelectionEdge : Dark.Border, 1.5f);
		g.FillEllipse(fill, bounds);
		g.DrawEllipse(border, bounds);
		TextRenderer.DrawText(g, Text, Font, glyphrect, Enabled ? Dark.Text : Dark.Border,
			TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
	}
}
