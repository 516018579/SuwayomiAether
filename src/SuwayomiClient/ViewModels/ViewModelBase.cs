using CommunityToolkit.Mvvm.ComponentModel;

namespace Suwayomi.Client.ViewModels;

public abstract class ViewModelBase : ObservableObject
{
    private bool _isBusy;
    private string? _error;

    public bool IsBusy
    {
        get => _isBusy;
        protected set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(ShowSkeleton));
                OnPropertyChanged(nameof(IsIdle));
                OnBusyChanged();
            }
        }
    }

    /// <summary>供派生视图模型挂接：用于暴露额外的、依赖忙碌状态的标志位。</summary>
    protected virtual void OnBusyChanged()
    {
    }

    public bool IsIdle => !_isBusy;

    /// <summary>首次加载进行中、且还没有任何内容可显示时为 true。</summary>
    public virtual bool ShowSkeleton => false;

    public string? Error
    {
        get => _error;
        protected set
        {
            if (SetProperty(ref _error, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrEmpty(_error);

    protected void ClearError() => Error = null;
}
