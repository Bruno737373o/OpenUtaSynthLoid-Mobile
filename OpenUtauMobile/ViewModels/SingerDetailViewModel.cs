using System;
using System.Collections.Immutable;
using System.Reactive;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Plugin.Abstractions;
using OpenUtauMobile.Services;
using OpenUtauMobile.Services.Dialogs;
using OpenUtauMobile.Services.Platform;
using OpenUtauMobile.Services.SingerPlugins;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Serilog;

namespace OpenUtauMobile.ViewModels;

public class SingerDetailViewModel : NavigateViewModelBase, IDisposable
{
    public ReactiveCommand<Unit, Unit> BackCommand { get; }
    public ReactiveCommand<Unit, Unit> DeleteCommand { get; }
    public ReactiveCommand<SingerActionDescriptor, Unit> SingerActionCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenWebCommand { get; }
    public event Action<USinger>? SingerUninstalled;

    private USinger _singer;
    private readonly bool _isProviderSinger;
    private readonly IDisposable _favoriteSubscription;
    private Task<Bitmap?>? _avatarRequest;
    private Task<string>? _otherInfoRequest;

    // ── Basic Info ──
    /// <summary>外部歌手维护由提供方声明，禁止套用目录递归删除。</summary>
    public bool CanDelete => Services.SingerPlugins.BuiltinSingerMaintenance.CanUninstall(_singer)
        || (Services.SingerPlugins.SingerDeletionService.Find(_singer) is { } candidate
            && Services.SingerPlugins.SingerDeletionService.CanDelete(candidate));
    public ImmutableArray<SingerActionDescriptor> SingerActions { get; private set; }
    public bool HasSingerActions => !SingerActions.IsDefaultOrEmpty;

    public string SingerName => _singer.LocalizedName;
    public string SingerId => _singer.Id ?? string.Empty;
    public string SingerType => GetSingerTypeDisplay();
    public string Author => _singer.Author ?? string.Empty;
    public string Voice => _singer.Voice ?? string.Empty;
    public string Web => _singer.Web ?? string.Empty;
    public string Version => _singer.Version ?? string.Empty;
    [Reactive] public string OtherInfo { get; private set; } = string.Empty;
    public string Location => _singer.Location ?? string.Empty;
    public string DefaultPhonemizer => _singer.DefaultPhonemizer ?? string.Empty;

    // ── Display helpers ──
    public bool HasAuthor => !string.IsNullOrWhiteSpace(Author);
    public bool HasVoice => !string.IsNullOrWhiteSpace(Voice);
    public bool HasWeb => !string.IsNullOrWhiteSpace(Web);
    public bool HasVersion => !string.IsNullOrWhiteSpace(Version);
    public bool HasOtherInfo => !string.IsNullOrWhiteSpace(OtherInfo);
    public bool HasLocation => !string.IsNullOrWhiteSpace(Location);
    public bool HasDefaultPhonemizer => !string.IsNullOrWhiteSpace(DefaultPhonemizer);

    // ── Avatar ──
    [Reactive] public Bitmap? AvatarBitmap { get; private set; }
    public bool HasAvatar => AvatarBitmap != null;

    // ── Favorite ──
    [Reactive] public bool IsFavorite { get; set; }

    public SingerDetailViewModel(MainViewModel navigator, USinger singer) : base(navigator)
    {
        _singer = singer;
        _isProviderSinger = Services.SingerPlugins.SingerDeletionService.Find(singer) != null;

        BackCommand = ReactiveCommand.Create(OnBack);
        DeleteCommand = ReactiveCommand.CreateFromTask(OnDeleteAsync,
            this.WhenAnyValue(_ => _.CanDelete));
        SingerActions = SingerActionService.GetActions(singer);
        SingerActionCommand = ReactiveCommand.CreateFromTask<SingerActionDescriptor>(OnSingerActionAsync);

        // Create OpenWebCommand - enabled only when HasWeb is true
        IObservable<bool> canOpenWeb = this.WhenAnyValue(x => x.HasWeb);
        OpenWebCommand = ReactiveCommand.CreateFromTask(OnOpenWebAsync, canOpenWeb);

        IsFavorite = _singer.IsFavourite;

        _ = LoadAvatarAsync();
        _ = LoadOtherInfoAsync();

        // Sync favorite state back to singer
        _favoriteSubscription = this.WhenAnyValue(x => x.IsFavorite)
            .Subscribe(fav => _singer.IsFavourite = fav);
    }

    public void Dispose()
    {
        _favoriteSubscription.Dispose();
        _avatarRequest = null;
        _otherInfoRequest = null;
        AvatarBitmap = null;
        BackCommand.Dispose(); DeleteCommand.Dispose(); OpenWebCommand.Dispose(); SingerActionCommand.Dispose();
    }

    /// <summary>重新进入详情时换用刷新后的实例；已删除的歌手返回管理页。</summary>
    public override void OnNavigatedTo()
    {
        if (!_isProviderSinger) return;
        Services.SingerPlugins.SingerCandidate? candidate = Services.SingerPlugins.SingerDeletionService.Find(_singer);
        if (candidate?.Singer is not { } current)
        {
            Navigator.NavigateBack(this);
            return;
        }
        if (ReferenceEquals(_singer, current)) return;
        _singer = current;
        SingerActions = SingerActionService.GetActions(current);
        IsFavorite = current.IsFavourite;
        AvatarBitmap = null;
        this.RaisePropertyChanged(nameof(HasAvatar));
        _ = LoadAvatarAsync();
        _ = LoadOtherInfoAsync();
        string[] properties = [nameof(SingerName), nameof(SingerId), nameof(SingerType), nameof(Author), nameof(Voice),
            nameof(Web), nameof(Version), nameof(OtherInfo), nameof(Location), nameof(DefaultPhonemizer), nameof(HasAuthor), nameof(HasVoice),
            nameof(HasWeb), nameof(HasVersion), nameof(HasOtherInfo), nameof(HasLocation), nameof(HasDefaultPhonemizer),
            nameof(CanDelete), nameof(SingerActions), nameof(HasSingerActions)];
        foreach (string property in properties)
            this.RaisePropertyChanged(property);
    }
    /// <summary>头像准备好后更新详情；旧歌手的请求完成时跳过。</summary>
    private async Task LoadAvatarAsync()
    {
        Task<Bitmap?> request = _avatarRequest = SingerAvatarCache.GetAsync(_singer);
        Bitmap? avatar = await request;
        if (!ReferenceEquals(_avatarRequest, request)) return;
        AvatarBitmap = avatar;
        this.RaisePropertyChanged(nameof(HasAvatar));
    }

    /// <summary>内置神经声库的模型检查在后台执行，避免详情绑定重复读取文件。</summary>
    private async Task LoadOtherInfoAsync()
    {
        USinger singer = _singer;
        try
        {
            Task<string> request = _otherInfoRequest = singer is OpenUtau.Core.SynthV.SynthVSinger or OpenUtau.Core.Vocaloid.VocaloidSinger
                ? Task.Run(() => singer.OtherInfo ?? string.Empty)
                : Task.FromResult(singer.OtherInfo ?? string.Empty);
            string info = await request;
            if (!ReferenceEquals(_otherInfoRequest, request)) return;
            OtherInfo = info;
            this.RaisePropertyChanged(nameof(HasOtherInfo));
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "无法读取歌手详细信息 {Singer}", singer.Id);
        }
    }

    private string GetSingerTypeDisplay()
    {
        return Services.SingerPlugins.SingerTypePresentation.Name(_singer.SingerType);
    }

    private void OnBack()
    {
        Navigator.NavigateBack(this);
    }

    private async Task OnDeleteAsync()
    {
        if (await SingerDeletePopupService.ShowAsync(_singer))
        {
            SingerUninstalled?.Invoke(_singer);
            Navigator.NavigateBack(this);
        }
    }

    /// <summary>确认并运行提供方声明的操作，按刷新后的歌手状态更新详情。</summary>
    private async Task OnSingerActionAsync(SingerActionDescriptor action)
    {
        USinger singer = _singer;
        string? choice = await OptionConfirmPopupService.ShowAsync(action.DisplayName,
            action.Confirmation ?? action.Description,
            [new OptionConfirmOption(L.S("Common.Cancel"), "cancel", isDefault: true),
                new(action.DisplayName, "apply", isDestructive: action.IsDangerous)]);
        if (choice != "apply") return;
        try
        {
            await LoadingPopupService.RunAsync(action.DisplayName, _ => SingerActionService.ExecuteAsync(singer, action));
        }
        catch (Exception exception)
        {
            Log.Error(exception, "Singer action {Action} failed for {SingerId}", action.Id, singer.Id);
            ErrorDialogService.Show(new ErrorDialogViewModel(new ErrorMessageNotification(action.DisplayName, exception)));
        }

        if (SingerDeletionService.Find(singer) == null) SingerUninstalled?.Invoke(singer);
        OnNavigatedTo();
    }

    private async Task OnOpenWebAsync()
    {
        if (string.IsNullOrWhiteSpace(Web)) return;

        try
        {
            ExternalUrlLaunchResult result = await ExternalUrlService.OpenAsync(Web);
            if (!result.Succeeded) ToastService.Enqueue(L.S("About.Toast.OpenLinkFailed"));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to open web URL: {Url}", Web);
            ToastService.Enqueue(L.S("About.Toast.OpenLinkFailed"));
        }
    }
}
