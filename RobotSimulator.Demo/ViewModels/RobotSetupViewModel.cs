using System.ComponentModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RobotSimulator.Models;
using RobotSimulator.Services;

namespace RobotSimulator.ViewModels;

/// <summary>机器人向导状态、步骤校验、源配置加载与保存命令的 ViewModel。</summary>
public sealed class RobotSetupViewModel : ObservableObject
{
    private string _sourceDirectory = string.Empty;
    private IReadOnlyList<string> _modelFiles = [];
    private JointSetupViewModel[] _joints = CreateJoints();
    private JointSetupViewModel _selectedJoint;
    private int _stepIndex;
    private double _j23CouplingFactor;
    private bool _validated;
    private bool _hasUnsavedChanges;
    private string _validationMessage = string.Empty;
    private string _statusMessage = "选择保存有 Base、J1～J6 的 STEP 源模型目录。";

    /// <summary>初始化六轴向导草稿，连接步骤导航、目录选择与保存命令。</summary>
    public RobotSetupViewModel()
    {
        _selectedJoint = _joints[0];
        Flange.PropertyChanged += (_, _) => Invalidate();
        BindJoints();

        ChooseDirectoryCommand = new RelayCommand(ChooseDirectory);
        SaveCommand = new RelayCommand(SaveWithConfirmation, () => CanSave);
        ClosingCommand = new RelayCommand<CancelEventArgs>(OnClosing);
        BackCommand = new RelayCommand(() => SetStep(StepIndex - 1), () => CanGoBack);
        NextCommand = new RelayCommand(() => { if (StepIndex == 1) CheckAndNextJoint(); else Next(); }, () => CanGoNext);
        ValidateCommand = new RelayCommand(() => ValidateCurrent(), () => SourceDirectory.Length > 0);
        PreviousJointCommand = new RelayCommand(() => SelectedJoint = Joints[JointIndex - 1], () => CanGoToPreviousJoint);
        SetAxisDirectionCommand = new RelayCommand<string>(SetAxisDirection);
        UseExportPoseCommand = new RelayCommand(UseExportPose);
    }

    /// <summary>机器人品牌名称。</summary>
    public string Brand
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value)) Invalidate();
        }
    } = string.Empty;

    /// <summary>机器人型号名称。</summary>
    public string ModelName
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value)) Invalidate();
        }
    } = string.Empty;

    /// <summary>机器人底座 STEP 文件名。</summary>
    public string BaseFile
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value)) Invalidate();
        }
    } = string.Empty;

    /// <summary>向导请求选择机器人 STEP 源目录的回调。</summary>
    public Func<string?>? PickDirectoryRequested { get; set; }

    /// <summary>向导请求用户确认操作（参数为消息和标题）的回调。</summary>
    public Func<string, string, bool>? ConfirmRequested { get; set; }

    /// <summary>向导报告错误弹窗（参数为内容和标题）的回调。</summary>
    public Action<string, string>? ErrorOccurred { get; set; }

    /// <summary>末端法兰位置与朝向草稿参数组。</summary>
    public FlangePoseDraft Flange { get; } = new();

    /// <summary>已选中的机器人 STEP 源目录。</summary>
    public string SourceDirectory => _sourceDirectory;

    /// <summary>对应源目录输出的 <c>.robot.json</c> 配置文件路径。</summary>
    public string OutputPath => SourceDirectory.Length == 0 ? string.Empty : RobotImportService.GetConfigurationPath(SourceDirectory);

    /// <summary>当前源目录下发现的全部 STEP 模型文件名。</summary>
    public IReadOnlyList<string> ModelFiles => _modelFiles;

    /// <summary>J1～J6 六个关节草稿项列表。</summary>
    public IReadOnlyList<JointSetupViewModel> Joints => _joints;

    /// <summary>当前正在编辑的关节草稿项。</summary>
    public JointSetupViewModel SelectedJoint
    {
        get => _selectedJoint;
        set
        {
            if (value is null || !SetProperty(ref _selectedJoint, value)) return;
            OnPropertyChanged(nameof(JointProgress));
            OnPropertyChanged(nameof(JointConnection));
            OnPropertyChanged(nameof(NextButtonText));
            OnPropertyChanged(nameof(CanGoToPreviousJoint));
            PreviousJointCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>当前选中关节在六轴数组中的零基索引。</summary>
    private int JointIndex => Array.IndexOf(_joints, SelectedJoint);

    /// <summary>当前关节配置进度提示文案。</summary>
    public string JointProgress => $"现在只配置 {SelectedJoint.Name}（{JointIndex + 1} / 6）";

    /// <summary>当前关节与上一级零件的连接关系说明。</summary>
    public string JointConnection => $"在 CAD 中查看 {(JointIndex == 0 ? BaseFile : Joints[JointIndex - 1].ModelFile)} 与 {SelectedJoint.ModelFile} 的连接处，找到两者共用的旋转轴线。";

    /// <summary>是否允许从当前关节退回上一关节。</summary>
    public bool CanGoToPreviousJoint => StepIndex == 1 && JointIndex > 0;

    /// <summary>向导右下角推进按钮的动态文案。</summary>
    public string NextButtonText => StepIndex != 1 ? "下一步"
        : JointIndex < 5 ? $"检查 {SelectedJoint.Name}，再配置 J{JointIndex + 2}" : "检查 J6，再进入法兰配置";

    /// <summary>当前向导页序号（0～3）。</summary>
    public int StepIndex => _stepIndex;

    /// <summary>当前向导页标题。</summary>
    public string StepTitle => new[] { "1. 导入与模型对应", "2. 六轴关节参数", "3. 法兰坐标参数", "4. 校验与保存" }[StepIndex];

    /// <summary>当前向导页引导说明。</summary>
    public string StepDescription => new[]
    {
        "保留装配全局坐标，单位 mm；为基座和六轴分别选择一个 STEP 文件。",
        "一次完成一个关节：选零件 → 抄行程 → 量轴心 → 定方向 → 核对姿态，检查通过再配置下一轴。",
        "填写原始 STEP 姿态下的法兰中心及方向，供独立 Tool 安装使用。",
        "校验通过后保存源配置，再重新构建内嵌资源，并在仿真中逐轴验证运动。"
    }[StepIndex];

    /// <summary>底部当前状态摘要。</summary>
    public string StatusMessage => _statusMessage;

    /// <summary>参数校验结果或失败详情。</summary>
    public string ValidationMessage => _validationMessage;

    /// <summary>是否可返回上一步。</summary>
    public bool CanGoBack => StepIndex > 0;

    /// <summary>是否可推进到下一步。</summary>
    public bool CanGoNext => StepIndex < 3 && SourceDirectory.Length > 0;

    /// <summary>全部参数通过校验且停留在最后一步时允许保存。</summary>
    public bool CanSave => StepIndex == 3 && _validated;

    /// <summary>是否存在尚未保存的草稿变更。</summary>
    public bool HasUnsavedChanges => _hasUnsavedChanges;

    /// <summary>浏览并载入机器人源目录命令。</summary>
    public IRelayCommand ChooseDirectoryCommand { get; }

    /// <summary>校验覆盖确认后保存机器人配置命令。</summary>
    public IRelayCommand SaveCommand { get; }

    /// <summary>窗口关闭前询问未保存变更确认的命令。</summary>
    public IRelayCommand<CancelEventArgs> ClosingCommand { get; }

    /// <summary>返回向导上一步命令。</summary>
    public IRelayCommand BackCommand { get; }

    /// <summary>校验当前页或当前关节并推进向导命令。</summary>
    public IRelayCommand NextCommand { get; }

    /// <summary>手动重新执行全量参数校验命令。</summary>
    public IRelayCommand ValidateCommand { get; }

    /// <summary>切回上一关节草稿命令。</summary>
    public IRelayCommand PreviousJointCommand { get; }

    /// <summary>套用标准坐标轴旋转方向预设命令。</summary>
    public IRelayCommand<string> SetAxisDirectionCommand { get; }

    /// <summary>将模型导出参考角复制到启动复位角命令。</summary>
    public IRelayCommand UseExportPoseCommand { get; }

    /// <summary>载入所选机器人源 STEP 目录并预填已有配置或默认文件名匹配。</summary>
    public void SelectDirectory(string path)
    {
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (new DirectoryInfo(directory).Parent is null)
            throw new InvalidDataException("请选择以机器人型号命名的子目录。");
        var files = RobotImportService.GetModelFiles(directory);
        if (files.Count == 0) throw new InvalidDataException("目录中没有 STEP 模型；请先按同一装配坐标导出模型。");
        var existing = RobotImportService.LoadExisting(directory);
        foreach (var joint in _joints) joint.PropertyChanged -= OnJointChanged;
        _sourceDirectory = directory;
        _modelFiles = files;
        _joints = CreateJoints();
        if (existing is not null)
        {
            for (var i = 0; i < _joints.Length; i++) _joints[i].Load(existing.Joints[i]);
            _j23CouplingFactor = existing.J23CouplingFactor;
            Brand = existing.Brand;
            ModelName = existing.ModelName;
            BaseFile = existing.BaseFile;
            Flange.Load(existing.FlangeOrigin, existing.FlangeOrientation);
        }
        else
        {
            _j23CouplingFactor = 0;
            Brand = string.Empty;
            ModelName = new DirectoryInfo(directory).Name;
            BaseFile = MatchFile("Base.STEP");
            foreach (var joint in _joints) joint.ModelFile = MatchFile($"{joint.Name}.STEP");
            Flange.Clear();
        }
        _selectedJoint = _joints[0];
        BindJoints();
        _stepIndex = 0;
        _statusMessage = existing is null
            ? $"发现 {files.Count} 个 STEP；测量参数尚未填写。"
            : $"已读取现有配置：{Path.GetFileName(OutputPath)}。";
        Invalidate();
        _hasUnsavedChanges = false;
        OnPropertyChanged(string.Empty);
        UpdateCommands();
    }

    /// <summary>校验并原子写入当前机器人校准配置，返回输出文件路径。</summary>
    public string Save()
    {
        var path = RobotImportService.Save(SourceDirectory, BuildConfiguration());
        _hasUnsavedChanges = false;
        _validated = true;
        _statusMessage = $"已保存：{path}。请将此目录放入 Resources/Robots，重新构建并逐轴验证。";
        OnPropertyChanged(nameof(StatusMessage));
        UpdateCommands();
        return path;
    }

    /// <summary>通过视图回调拾取源目录，存在未保存输入时先请求用户确认。</summary>
    private void ChooseDirectory()
    {
        var folder = PickDirectoryRequested?.Invoke();
        if (string.IsNullOrWhiteSpace(folder)) return;
        if (HasUnsavedChanges
            && ConfirmRequested?.Invoke("更换目录会丢弃当前未保存的输入，是否继续？", "更换源目录") == false) return;
        try { SelectDirectory(folder); }
        catch (Exception exception) { ErrorOccurred?.Invoke(exception.Message, "机器人配置未完成"); }
    }

    /// <summary>若目标配置已存在则请求覆盖确认，再执行保存并将异常转为错误通知。</summary>
    private void SaveWithConfirmation()
    {
        if (File.Exists(OutputPath)
            && ConfirmRequested?.Invoke($"是否用当前校准参数覆盖源配置？\n{OutputPath}", "覆盖机器人源配置") == false) return;
        try { Save(); }
        catch (Exception exception) { ErrorOccurred?.Invoke(exception.Message, "机器人配置未完成"); }
    }

    /// <summary>关闭向导前若仍有未保存变更则向视图请求丢弃确认。</summary>
    private void OnClosing(CancelEventArgs? e)
    {
        if (e is not null
            && HasUnsavedChanges
            && ConfirmRequested?.Invoke("配置尚未保存，是否丢弃输入并关闭？", "未保存的配置") == false)
        {
            e.Cancel = true;
        }
    }

    /// <summary>验证当前向导步骤输入并通过后推进到下一步。</summary>
    private void Next()
    {
        try
        {
            if (StepIndex == 0)
            {
                if (string.IsNullOrWhiteSpace(Brand)) throw new InvalidDataException("请输入机器人品牌（如 KUKA、ABB）。");
                if (string.IsNullOrWhiteSpace(ModelName)) throw new InvalidDataException("请输入机器人型号名称。");
                if (RobotImportService.GetModelFiles(SourceDirectory).Count < 7)
                    throw new InvalidDataException("请先准备 Base 和 J1～J6 共七份独立 STEP 文件。");
                if (!ModelFiles.Contains(BaseFile) || !File.Exists(Path.Combine(SourceDirectory, BaseFile)))
                    throw new InvalidDataException("请选择源目录中的基座 STEP 文件。");
            }
            else if (StepIndex == 1) BuildConfiguration(includeFlange: false);
            else BuildConfiguration();
            SetStep(StepIndex + 1);
            if (StepIndex == 3) ValidateCurrent();
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            SetValidation(exception.Message, false);
        }
    }

    /// <summary>校验当前选中关节的模型文件与轴线参数，通过后跳转到下一关节或法兰步骤。</summary>
    private void CheckAndNextJoint()
    {
        if (StepIndex != 1) return;
        try
        {
            ValidateJointDraft(SelectedJoint);
            SetValidation(string.Empty, false);
            var completed = SelectedJoint.Name;
            if (JointIndex < 5) SelectedJoint = Joints[JointIndex + 1];
            else { Next(); if (StepIndex != 2) return; }
            _statusMessage = $"{completed} 的文件与数值检查通过；运动方向仍需在仿真中核对。";
            OnPropertyChanged(nameof(StatusMessage));
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            SetValidation(exception.Message, false);
        }
    }

    /// <summary>校验单个关节的模型唯一性、数值范围及方向向量并生成配置对象。</summary>
    private JointConfiguration ValidateJointDraft(JointSetupViewModel joint)
    {
        try
        {
            RobotImportService.ValidateFile(SourceDirectory, joint.ModelFile);
            if (joint.ModelFile.Equals(BaseFile, StringComparison.OrdinalIgnoreCase)
                || Joints.Any(other => other != joint && other.ModelFile.Equals(joint.ModelFile, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("模型文件与基座或其他关节重复，请重新选择。");
            var configuration = joint.ToConfiguration();
            RobotConfigurationStore.ValidateJoint(configuration, Array.IndexOf(_joints, joint));
            return configuration;
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            SelectedJoint = joint;
            if (StepIndex > 1) SetStep(1);
            throw new InvalidDataException($"{joint.Name}：{exception.Message}", exception);
        }
    }

    /// <summary>将标准坐标轴预设（±X/±Y/±Z）填入当前选中关节的旋转方向向量。</summary>
    private void SetAxisDirection(string? axis)
    {
        var direction = axis switch
        {
            "+X" => (1, 0, 0), "-X" => (-1, 0, 0),
            "+Y" => (0, 1, 0), "-Y" => (0, -1, 0),
            "+Z" => (0, 0, 1), "-Z" => (0, 0, -1), _ => (0, 0, 0)
        };
        if (direction == (0, 0, 0)) return;
        SelectedJoint.DirectionX = Format(direction.Item1);
        SelectedJoint.DirectionY = Format(direction.Item2);
        SelectedJoint.DirectionZ = Format(direction.Item3);
    }

    /// <summary>将当前关节的模型参考角直接复制为启动默认初始角。</summary>
    private void UseExportPose()
    {
        try
        {
            Parse(SelectedJoint.ModelReferenceAngle, $"{SelectedJoint.Name} 模型导出角度");
            SelectedJoint.HomeAngle = SelectedJoint.ModelReferenceAngle;
        }
        catch (InvalidDataException exception) { SetValidation(exception.Message, false); }
    }

    /// <summary>执行完整机器人配置校验并更新向导验证提示文本。</summary>
    private bool ValidateCurrent()
    {
        try
        {
            BuildConfiguration();
            SetValidation("参数与文件校验通过。保存后仍需在仿真中检查轴心、正方向和参考姿态。", true);
            return true;
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            SetValidation(exception.Message, false);
            return false;
        }
    }

    /// <summary>收集当前向导字段构造完整 <see cref="RobotConfiguration"/> 并调用核心规则校验。</summary>
    private RobotConfiguration BuildConfiguration(bool includeFlange = true)
    {
        ValidateModels();
        var configuration = new RobotConfiguration
        {
            Brand = Brand.Trim(),
            ModelName = ModelName.Trim(),
            BaseFile = BaseFile,
            J23CouplingFactor = _j23CouplingFactor,
            Joints = Joints.Select(ValidateJointDraft).ToArray(),
            FlangeOrigin = includeFlange ? Flange.ToOrigin() : new VectorConfiguration(),
            FlangeOrientation = includeFlange ? Flange.ToOrientation() : new OrientationConfiguration()
        };
        RobotConfigurationStore.Validate(configuration);
        return configuration;
    }

    /// <summary>检查目录、品牌、型号名及七个 STEP 源文件是否存在。</summary>
    private void ValidateModels()
    {
        if (SourceDirectory.Length == 0) throw new InvalidDataException("请先选择机器人源模型目录。");
        if (string.IsNullOrWhiteSpace(Brand)) throw new InvalidDataException("请输入机器人品牌（如 KUKA、ABB）。");
        if (string.IsNullOrWhiteSpace(ModelName)) throw new InvalidDataException("请输入机器人型号名称。");
        RobotImportService.ValidateFiles(SourceDirectory, BaseFile, Joints.Select(joint => joint.ModelFile));
    }

    /// <summary>切换当前向导页索引并重置页内校验提示。</summary>
    private void SetStep(int index)
    {
        _stepIndex = Math.Clamp(index, 0, 3);
        _validationMessage = string.Empty;
        OnPropertyChanged(nameof(StepIndex)); OnPropertyChanged(nameof(StepTitle)); OnPropertyChanged(nameof(StepDescription));
        OnPropertyChanged(nameof(ValidationMessage));
        UpdateCommands();
    }

    /// <summary>订阅全部关节草稿模型的属性变更事件。</summary>
    private void BindJoints()
    {
        foreach (var joint in _joints) joint.PropertyChanged += OnJointChanged;
    }

    /// <summary>响应单轴参数编辑，刷新运动链连线提示并使已校验标记失效。</summary>
    private void OnJointChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(JointSetupViewModel.ModelFile)) OnPropertyChanged(nameof(JointConnection));
        Invalidate();
    }

    /// <summary>标记表单存在未保存修改并清空已通过校验状态。</summary>
    private void Invalidate()
    {
        _hasUnsavedChanges = SourceDirectory.Length > 0;
        SetValidation(string.Empty, false);
    }

    /// <summary>更新校验消息与保存按钮可用状态。</summary>
    private void SetValidation(string message, bool valid)
    {
        _validated = valid;
        _validationMessage = message;
        OnPropertyChanged(nameof(ValidationMessage));
        OnPropertyChanged(nameof(CanSave));
        SaveCommand.NotifyCanExecuteChanged();
    }

    /// <summary>刷新向导导航与校验命令的可执行状态。</summary>
    private void UpdateCommands()
    {
        OnPropertyChanged(nameof(CanGoBack)); OnPropertyChanged(nameof(CanGoNext)); OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(NextButtonText));
        BackCommand.NotifyCanExecuteChanged(); NextCommand.NotifyCanExecuteChanged();
        ValidateCommand.NotifyCanExecuteChanged(); SaveCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanGoToPreviousJoint));
        PreviousJointCommand.NotifyCanExecuteChanged();
    }

    /// <summary>按忽略大小写的文件名在当前目录模型列表中进行默认匹配。</summary>
    private string MatchFile(string name) => ModelFiles.FirstOrDefault(file => file.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
    /// <summary>创建按 J1～J6 顺序排列的六轴向导草稿项。</summary>
    private static JointSetupViewModel[] CreateJoints() => Enumerable.Range(1, 6).Select(index => new JointSetupViewModel($"J{index}")).ToArray();
    /// <summary>以不变区域性格式把双精度配置数值转换为可编辑字符串。</summary>
    internal static string Format(double value) => value.ToString("R", CultureInfo.InvariantCulture);
    /// <summary>按不变区域性小数点解析并校验为有限双精度数值。</summary>
    internal static double Parse(string text, string name)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
            throw new InvalidDataException($"{name}：请填写有效数值，使用小数点，单位按字段标注。");
        return value;
    }
}

/// <summary>向导中末端法兰中心与朝向的可编辑文本草稿。</summary>
public sealed class FlangePoseDraft : ObservableObject
{
    /// <summary>法兰中心 X 文本。</summary>
    public string X { get => field; set => SetProperty(ref field, value); } = string.Empty;
    /// <summary>法兰中心 Y 文本。</summary>
    public string Y { get => field; set => SetProperty(ref field, value); } = string.Empty;
    /// <summary>法兰中心 Z 文本。</summary>
    public string Z { get => field; set => SetProperty(ref field, value); } = string.Empty;
    /// <summary>法兰方向 A 角文本。</summary>
    public string A { get => field; set => SetProperty(ref field, value); } = string.Empty;
    /// <summary>法兰方向 B 角文本。</summary>
    public string B { get => field; set => SetProperty(ref field, value); } = string.Empty;
    /// <summary>法兰方向 C 角文本。</summary>
    public string C { get => field; set => SetProperty(ref field, value); } = string.Empty;

    /// <summary>清空全部法兰坐标编辑字段。</summary>
    internal void Clear() => X = Y = Z = A = B = C = string.Empty;

    /// <summary>从已有法兰配置填充文本字段。</summary>
    internal void Load(VectorConfiguration origin, OrientationConfiguration orientation)
    {
        X = RobotSetupViewModel.Format(origin.X);
        Y = RobotSetupViewModel.Format(origin.Y);
        Z = RobotSetupViewModel.Format(origin.Z);
        A = RobotSetupViewModel.Format(orientation.A);
        B = RobotSetupViewModel.Format(orientation.B);
        C = RobotSetupViewModel.Format(orientation.C);
    }

    /// <summary>解析并校验法兰中心 XYZ 坐标。</summary>
    internal VectorConfiguration ToOrigin() => new()
    {
        X = RobotSetupViewModel.Parse(X, "法兰中心 X"),
        Y = RobotSetupViewModel.Parse(Y, "法兰中心 Y"),
        Z = RobotSetupViewModel.Parse(Z, "法兰中心 Z")
    };

    /// <summary>解析并校验法兰方向 Rz(A)·Ry(B)·Rx(C) 角度。</summary>
    internal OrientationConfiguration ToOrientation() => new()
    {
        A = RobotSetupViewModel.Parse(A, "法兰 A"),
        B = RobotSetupViewModel.Parse(B, "法兰 B"),
        C = RobotSetupViewModel.Parse(C, "法兰 C")
    };
}

/// <summary>向导中单个关节的参数编辑草稿行模型。</summary>
public sealed class JointSetupViewModel(string name) : ObservableObject
{
    /// <summary>关节名称（J1～J6）。</summary>
    public string Name { get; } = name;
    /// <summary>对应的 STEP 模型文件名。</summary>
    public string ModelFile { get => field; set => SetProperty(ref field, value); } = string.Empty;
    /// <summary>最小角度文本。</summary>
    public string Minimum { get => field; set => SetProperty(ref field, value); } = string.Empty;
    /// <summary>最大角度文本。</summary>
    public string Maximum { get => field; set => SetProperty(ref field, value); } = string.Empty;
    /// <summary>启动默认角文本。</summary>
    public string HomeAngle { get => field; set => SetProperty(ref field, value); } = string.Empty;
    /// <summary>模型导出时参考角文本。</summary>
    public string ModelReferenceAngle { get => field; set => SetProperty(ref field, value); } = string.Empty;
    /// <summary>旋转轴心 X 文本。</summary>
    public string OriginX { get => field; set => SetProperty(ref field, value); } = string.Empty;
    /// <summary>旋转轴心 Y 文本。</summary>
    public string OriginY { get => field; set => SetProperty(ref field, value); } = string.Empty;
    /// <summary>旋转轴心 Z 文本。</summary>
    public string OriginZ { get => field; set => SetProperty(ref field, value); } = string.Empty;
    /// <summary>旋转方向向量 X 分量文本。</summary>
    public string DirectionX { get => field; set => SetProperty(ref field, value); } = string.Empty;
    /// <summary>旋转方向向量 Y 分量文本。</summary>
    public string DirectionY { get => field; set => SetProperty(ref field, value); } = string.Empty;
    /// <summary>旋转方向向量 Z 分量文本。</summary>
    public string DirectionZ { get => field; set => SetProperty(ref field, value); } = string.Empty;

    /// <summary>把文本草稿字段解析并校验为不可变的 <see cref="JointConfiguration"/>。</summary>
    internal JointConfiguration ToConfiguration() => new()
    {
        Name = Name, ModelFile = ModelFile,
        Minimum = RobotSetupViewModel.Parse(Minimum, $"{Name} 最小角"),
        Maximum = RobotSetupViewModel.Parse(Maximum, $"{Name} 最大角"),
        HomeAngle = RobotSetupViewModel.Parse(HomeAngle, $"{Name} 启动角"),
        ModelReferenceAngle = RobotSetupViewModel.Parse(ModelReferenceAngle, $"{Name} 模型导出时的关节角"),
        AxisOrigin = new VectorConfiguration
        {
            X = RobotSetupViewModel.Parse(OriginX, $"{Name} 轴心 X"),
            Y = RobotSetupViewModel.Parse(OriginY, $"{Name} 轴心 Y"),
            Z = RobotSetupViewModel.Parse(OriginZ, $"{Name} 轴心 Z")
        },
        AxisDirection = new VectorConfiguration
        {
            X = RobotSetupViewModel.Parse(DirectionX, $"{Name} 方向 X"),
            Y = RobotSetupViewModel.Parse(DirectionY, $"{Name} 方向 Y"),
            Z = RobotSetupViewModel.Parse(DirectionZ, $"{Name} 方向 Z")
        }
    };

    /// <summary>从已有 <see cref="JointConfiguration"/> 回填关节向导编辑字段。</summary>
    internal void Load(JointConfiguration joint)
    {
        ModelFile = joint.ModelFile;
        Minimum = RobotSetupViewModel.Format(joint.Minimum); Maximum = RobotSetupViewModel.Format(joint.Maximum);
        HomeAngle = RobotSetupViewModel.Format(joint.HomeAngle); ModelReferenceAngle = RobotSetupViewModel.Format(joint.ModelReferenceAngle);
        OriginX = RobotSetupViewModel.Format(joint.AxisOrigin.X); OriginY = RobotSetupViewModel.Format(joint.AxisOrigin.Y); OriginZ = RobotSetupViewModel.Format(joint.AxisOrigin.Z);
        DirectionX = RobotSetupViewModel.Format(joint.AxisDirection.X); DirectionY = RobotSetupViewModel.Format(joint.AxisDirection.Y); DirectionZ = RobotSetupViewModel.Format(joint.AxisDirection.Z);
    }
}
