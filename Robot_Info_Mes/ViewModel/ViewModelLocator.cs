using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace Robot_Info_Mes.ViewModel
{
    /// <summary>
    /// 把 XAML 的静态资源入口连接到依赖注入容器，使 Client 与 Server 页面共享同一套视图模型解析方式。
    /// </summary>
    public class ViewModelLocator
    {
        /// <summary>
        /// 建立应用级服务容器并登记主视图模型。
        /// </summary>
        public ViewModelLocator()
        {
            // Locator 在 App.xaml 中只创建一次，因此该根容器负责整个进程内的 Robot_Info_VM 生命周期。
            Ioc.Default.ConfigureServices(
                new ServiceCollection()
                    .AddScoped<Robot_Info_VM>()
                    .BuildServiceProvider());
        }

        /// <summary>
        /// 供 XAML 通过 ViewModelLocator.Robot_Info_VM 获取主视图模型。
        /// </summary>
        public static Robot_Info_VM? Robot_Info_VM => Ioc.Default.GetService<Robot_Info_VM>();
    }
}
