// Headless checks use the real view model without loading the Windows App SDK.
namespace Microsoft.UI.Xaml.Data;

[AttributeUsage(AttributeTargets.Class)]
internal sealed class BindableAttribute : Attribute;
