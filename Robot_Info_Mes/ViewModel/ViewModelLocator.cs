using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace Robot_Info_Mes.ViewModel;

/// <summary>将 XAML 静态资源入口绑定到依赖注入容器。</summary>
public class ViewModelLocator
{
    /// <summary>初始化根服务容器并注册主视图模型。</summary>
    public ViewModelLocator()
        => Ioc.Default.ConfigureServices(new ServiceCollection().AddScoped<Robot_Info_VM>().BuildServiceProvider());

    /// <summary>供 XAML 页面绑定的主视图模型单例。</summary>
    public static Robot_Info_VM? Robot_Info_VM => Ioc.Default.GetService<Robot_Info_VM>();
}
