using System.Collections.ObjectModel;

namespace SampleApp.ViewModels;

public class PersonViewModel
{
    /// <summary>Display name of the person.</summary>
    public string Name { get; set; } = "Ada";
    public int Age { get; set; } = 36;
}

/// <summary>Design-time and runtime data for <c>DemoView</c>.</summary>
public class MainViewModel
{
    /// <summary>Title shown at the top of the view.</summary>
    public string Title { get; set; } = "Demo";
    public int Count { get; set; } = 3;
    public bool IsBusy { get; set; }
    public PersonViewModel Person { get; } = new();
    public ObservableCollection<PersonViewModel> People { get; } = new() { new PersonViewModel(), new PersonViewModel { Name = "Grace", Age = 45 } };

    /// <summary>Adds a person; bound as a command (Command="{Binding AddPerson}").</summary>
    public void AddPerson() => People.Add(new PersonViewModel { Name = "New" });
}
