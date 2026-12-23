using System.Collections.ObjectModel;
using Avalonia.Media;

namespace SampleApp.ViewModels;

/// <summary>A person tasks are assigned to.</summary>
public class MemberViewModel
{
    public string Name { get; set; } = "";

    /// <summary>Two letters shown in the avatar.</summary>
    public string Initials { get; set; } = "";

    public IBrush AvatarBrush { get; set; } = Brushes.SlateGray;
}

/// <summary>One row of the task list.</summary>
public class TaskItemViewModel
{
    public string Title { get; set; } = "";
    public string Project { get; set; } = "";
    public MemberViewModel Assignee { get; set; } = new();
    public string Due { get; set; } = "";
    public string Status { get; set; } = "";

    /// <summary>Background of the status label.</summary>
    public IBrush StatusBrush { get; set; } = Brushes.Gray;
    public bool IsDone { get; set; }
}

/// <summary>An entry of the sidebar.</summary>
public class NavItemViewModel
{
    public string Label { get; set; } = "";

    /// <summary>A symbol from the Segoe Fluent Icons font, e.g. "\uE8F1".</summary>
    public string Icon { get; set; } = "";
    public int Count { get; set; }
    public bool HasCount => Count > 0;
}

/// <summary>Design-time and runtime data for <c>TasksView</c>.</summary>
public class TasksViewModel
{
    private static readonly MemberViewModel Mia = new() { Name = "Mia Chen", Initials = "MC", AvatarBrush = new SolidColorBrush(Color.Parse("#6D28D9")) };
    private static readonly MemberViewModel Leo = new() { Name = "Leo Park", Initials = "LP", AvatarBrush = new SolidColorBrush(Color.Parse("#0369A1")) };
    private static readonly MemberViewModel Nina = new() { Name = "Nina Rossi", Initials = "NR", AvatarBrush = new SolidColorBrush(Color.Parse("#C2410C")) };
    private static readonly MemberViewModel Omar = new() { Name = "Omar Haddad", Initials = "OH", AvatarBrush = new SolidColorBrush(Color.Parse("#047857")) };

    private static readonly IBrush Urgent = new SolidColorBrush(Color.Parse("#C62828"));
    private static readonly IBrush InProgress = new SolidColorBrush(Color.Parse("#2563EB"));
    private static readonly IBrush InReview = new SolidColorBrush(Color.Parse("#B45309"));
    private static readonly IBrush Planned = new SolidColorBrush(Color.Parse("#64748B"));
    private static readonly IBrush Done = new SolidColorBrush(Color.Parse("#15803D"));

    public string Title { get; set; } = "My tasks";
    public string Subtitle { get; set; } = "Sprint 24 · ends Friday";
    public MemberViewModel CurrentUser { get; } = Mia;

    public int OpenCount { get; set; } = 12;
    public int InProgressCount { get; set; } = 5;
    public int CompletedCount { get; set; } = 18;

    /// <summary>Share of the sprint's tasks that are done, 0 to 100.</summary>
    public double SprintProgress { get; set; } = 64;

    public ObservableCollection<NavItemViewModel> Navigation { get; } = new()
    {
        new NavItemViewModel { Label = "Inbox", Icon = "\uE715", Count = 4 },
        new NavItemViewModel { Label = "My tasks", Icon = "\uE73A", Count = 12 },
        new NavItemViewModel { Label = "Projects", Icon = "\uE8B7" },
        new NavItemViewModel { Label = "Calendar", Icon = "\uE787" },
        new NavItemViewModel { Label = "Reports", Icon = "\uE9D2" },
    };

    public ObservableCollection<TaskItemViewModel> Tasks { get; } = new()
    {
        new TaskItemViewModel { Title = "Fix crash when exporting to PDF", Project = "Desktop app", Assignee = Leo, Due = "Today", Status = "Urgent", StatusBrush = Urgent },
        new TaskItemViewModel { Title = "Design the onboarding screens", Project = "Mobile app", Assignee = Mia, Due = "Dec 27", Status = "In review", StatusBrush = InReview },
        new TaskItemViewModel { Title = "Move settings to the new API", Project = "Backend", Assignee = Omar, Due = "Dec 29", Status = "In progress", StatusBrush = InProgress },
        new TaskItemViewModel { Title = "Write the release notes for 2.4", Project = "Website", Assignee = Nina, Due = "Jan 3", Status = "Planned", StatusBrush = Planned },
        new TaskItemViewModel { Title = "Update the app icons", Project = "Design", Assignee = Mia, Due = "Dec 20", Status = "Done", StatusBrush = Done, IsDone = true },
    };

    /// <summary>Adds an empty task at the top; bound as a command (Command="{Binding AddTask}").</summary>
    public void AddTask() => Tasks.Insert(0, new TaskItemViewModel { Title = "New task", Project = "Inbox", Assignee = Mia, Due = "—", Status = "Planned", StatusBrush = Planned });
}
