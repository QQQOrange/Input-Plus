using System;
using System.Collections.Generic;
using System.Text;

namespace InputPlus.Core.Qbar;

/// <summary>
/// 自研拼音转换内核：汉字 → 全拼 / 首字母。
///
/// 数据与算法都在本文件内：一张按音节归组的常用汉字表 + 单遍字符扫描，
/// 不依赖任何外部拼音组件或词典。多音字按常用读音收录；
/// ASCII 字母数字原样保留，未收录的汉字保留原字，其余标点与分隔符跳过。
/// </summary>
internal static class ChinesePinyin
{
    private static readonly Dictionary<char, string> Map = BuildMap();

    private static Dictionary<char, string> BuildMap()
    {
        var map = new Dictionary<char, string>(4096);
        foreach (string row in Table.Split('|'))
        {
            int colon = row.IndexOf(':');
            if (colon <= 0 || colon >= row.Length - 1) continue;
            string pinyin = row.Substring(colon + 1);
            for (int i = 0; i < colon; i++)
            {
                char ch = row[i];
                if (!map.ContainsKey(ch)) map[ch] = pinyin;
            }
        }
        return map;
    }

    private static string ReadingOf(char c) => Map.TryGetValue(c, out string? p) ? p : "";

    private static bool IsHan(char c) => c >= 0x3400 && c <= 0x9FFF;

    /// <summary>全拼：汉字取拼音，ASCII 字母数字保留（小写），其它字符跳过。</summary>
    internal static string ToFull(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length * 4);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (IsHan(c))
            {
                string py = ReadingOf(c);
                if (py.Length > 0) sb.Append(py);
                else sb.Append(char.ToLowerInvariant(c));
            }
            else if (c < 128 && char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }
        return sb.ToString();
    }

    /// <summary>首字母（大写）：汉字取拼音首字母，ASCII 字母数字保留并转大写，其它字符跳过。</summary>
    internal static string ToInitials(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (IsHan(c))
            {
                string py = ReadingOf(c);
                if (py.Length > 0) sb.Append(char.ToUpperInvariant(py[0]));
                else if (sb.Length == 0 || sb[^1] != char.ToUpperInvariant(c)) sb.Append(c);
            }
            else if (c < 128 && char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToUpperInvariant(c));
            }
        }
        return sb.ToString();
    }

    /* 常用汉字按音节归组。数据为项目自维护的字表。 */
    private const string Table = "啊阿呵腌锕:a|爱哎哀埃挨矮碍艾唉癌蔼霭:ai|安按暗岸案俺氨鞍庵:an|昂盎:ang|奥傲澳凹熬敖袄翱拗:ao|八把爸吧拔巴罢霸坝靶芭扒叭疤笆:ba|白百摆败拜柏掰:bai|办半班般板版搬伴扮瓣拌斑颁:ban|帮棒绑榜邦傍膀磅蚌:bang|包报保宝抱暴爆薄饱堡胞剥雹鲍:bao|被北备背杯倍贝悲碑卑辈焙:bei|本笨奔苯:ben|崩绷泵蹦甭:beng|比必笔闭币毕避鼻壁逼臂碧弊蔽毙璧庇痹:bi|变边便编遍辩辨鞭贬扁:bian|表标彪镖膘:biao|别憋瘪:bie|宾滨彬殡鬓:bin|并兵病冰饼柄秉丙:bing|波播伯博拨脖膊泊勃玻驳搏:bo|不部步布补捕卜哺簿埠:bu|擦:ca|才采菜彩财猜裁材踩:cai|参餐残惨灿蚕:can|藏仓苍舱沧:can_g|草操曹槽糙:cao|测策侧册厕:ce|层曾蹭:ceng|查差茶插叉察岔刹诧:cha|拆柴:chai|产缠颤馋禅铲:chan|长常场厂唱昌肠畅偿倡敞:chang|超朝潮炒抄吵钞巢:chao|车彻撤扯澈:che|陈沉尘晨趁衬臣称辰:chen|成城程承乘诚惩撑呈橙:cheng|吃持池迟尺翅齿赤斥驰耻:chi|冲重充虫崇宠:chong|抽愁丑臭酬仇筹绸:chou|出处初除楚触畜厨储础:chu|传穿船川串喘:chuan|创窗床闯:chuang|吹垂锤炊:chui|春纯唇蠢醇:chun|戳绰:chuo|此次词辞刺慈磁瓷伺雌:ci|从丛聪葱匆:cong|凑:cou|粗促醋簇:cu|窜篡:cuan|催脆翠摧崔:cui|存村寸:cun|错措挫搓:cuo|大打达答搭哒瘩:da|带代待戴袋呆贷怠逮:dai|但单担蛋淡丹弹胆旦诞氮:dan|当党挡档荡:dang|到道导倒岛刀稻盗悼:dao|的得德地:de|等登灯邓凳瞪:deng|第低底敌帝弟递抵滴迪笛堤:di|点电店典殿垫颠淀掂:dian|调掉钓吊雕刁:diao|跌爹叠蝶碟谍:die|定顶订丁盯钉鼎:ding|丢:diu|动东冬栋洞懂冻董:dong|都斗豆抖陡逗兜:dou|度读独督毒堵肚渡杜睹赌镀:du|段短断端锻:duan|对队堆兑:dui|顿盾蹲敦吨钝囤:dun|多夺朵躲舵惰堕:duo|额饿恶俄鹅蛾扼遏鄂:e|恩嗯:en|二儿而耳尔饵:er|发法罚伐乏阀筏:fa|反犯饭翻番范烦凡繁返贩帆:fan|方放房防访仿纺芳妨:fang|非飞费肥废肺妃沸匪:fei|分份粉奋纷芬坟粪愤:fen|风封峰疯丰锋凤奉缝逢讽:feng|佛:fo|否:fou|服副复福富付负父附妇幅府腐扶浮符伏傅腹辅赴肤敷俘:fu|嘎:ga|该改盖概钙:gai|干感敢赶甘肝杆竿尴:gan|刚钢港岗缸纲:gang|高告稿搞糕膏:gao|个各哥歌格割隔阁革葛鸽:ge|给:gei|跟根:gen|更耕梗庚:geng|工公共功供攻宫恭巩贡:gong|够狗购构沟钩苟:gou|古故顾股鼓固姑孤谷骨雇估菇:gu|挂瓜寡刮卦:gua|怪乖拐:guai|关管观官馆贯惯冠罐灌:guan|光广逛:guang|规贵归鬼柜桂轨龟硅跪:gui|滚棍:gun|过国果锅裹郭:guo|哈:ha|还海害孩亥骇:hai|汉含汗寒喊函韩憾罕旱:han|行航杭:hang|好号毫豪浩耗嚎:hao|和合何河喝核荷盒贺赫褐鹤:he|黑嘿:hei|很恨痕狠:hen|横恒衡哼:heng|红宏洪虹轰烘鸿:hong|后候厚猴喉吼:hou|户护呼胡湖忽虎互糊狐壶葫蝴:hu|话化花画华滑划哗:hua|坏怀淮:huai|换环欢缓患唤幻焕:huan|黄皇荒慌晃谎煌:huang|会回灰挥恢辉毁悔慧惠汇绘贿:hui|混婚魂浑昏:hun|活火或货获伙祸惑:huo|机几及计记级极集基济己纪际系技既继急击鸡积激迹季寄挤吉剂疾籍:ji|家加价假架佳甲夹嘉驾嫁稼:jia|见间建件简检减坚尖键健剑渐监肩兼箭舰荐鉴践:jian|将讲江奖降强酱疆姜匠:jiang|叫教交角脚较觉焦胶郊骄浇狡绞轿:jiao|接解结界节街借介姐届皆截戒杰捷洁:jie|进近金今紧尽仅禁劲津锦谨晋浸:jin|经精京静境景警竟镜竞敬径晶睛惊井:jing|窘:jiong|就九久旧酒救究纠舅韭:jiu|局举句具居据剧巨拒聚惧距锯菊桔:ju|卷捐倦眷圈:juan|决绝掘倔爵:jue|军均君俊菌郡峻:jun|卡咖喀:ka|开凯慨:kai|看刊砍堪坎:kan|抗康扛炕慷:kang|考靠烤拷:kao|可科客课刻克颗壳渴咳棵:ke|肯啃恳垦:ken|坑:keng|空控孔恐:kong|口扣抠寇:kou|苦哭库裤酷枯窟:ku|跨夸垮挎:kua|快块筷:kuai|宽款:kuan|况框矿狂筐:kuang|亏愧溃馈葵:kui|困昆捆:kun|扩阔括廓:kuo|拉啦垃辣蜡腊喇:la|来赖莱:lai|兰蓝篮栏拦烂懒览缆:lan|浪狼朗郎廊:lang|老劳牢捞涝:lao|了乐勒:le|类累泪雷蕾垒:lei|冷愣棱:leng|里理力立利例离历李礼丽厉励粒隶梨犁莉黎璃:li|俩:lia|联连脸练炼恋链廉怜莲:lian|两量亮良凉粮梁辆谅:liang|料疗辽聊撩寥:liao|列烈裂猎劣:lie|林临邻淋琳鳞:lin|令另零领灵铃龄陵岭:ling|六流留刘柳溜硫:liu|龙隆笼拢聋:long|楼漏露陋搂:lou|路录陆鲁炉鹿卢芦颅:lu|乱卵:luan|略掠:lue|论轮伦沦:lun|落罗络洛逻锣骡:luo|绿律率旅虑滤履铝:lv|吗妈马麻码骂嘛玛:ma|买卖迈埋脉麦:mai|满慢漫曼蛮瞒馒:man|忙盲茫芒莽:mang|毛猫冒帽贸矛茂貌:mao|么:me|没美每梅妹媒煤眉霉枚:mei|门们闷:men|梦猛蒙盟萌锰:meng|米密迷秘蜜眯觅谜:mi|面棉免勉眠绵:mian|秒妙苗描瞄:miao|灭蔑:mie|民敏明闽抿:min|名命鸣铭:ming|谬:miu|模末摸磨魔默墨莫陌沫漠:mo|某谋:mou|目木母幕慕牧墓亩姆穆:mu|拿哪那纳钠娜呐:na|奶耐乃奈:nai|南难男楠喃:nan|囊:nang|脑闹恼挠:nao|呢:ne|内馁:nei|嫩:nen|能:neng|你尼泥拟逆腻匿妮霓:ni|年念粘碾撵:nian|娘酿:niang|鸟尿:niao|捏聂镍孽:nie|您:nin|宁凝拧泞:ning|牛扭纽钮:niu|弄农浓脓:nong|怒努奴弩:nu|暖:nuan|诺挪懦糯:nuo|女:nv|虐:nve|哦噢:o|欧偶呕殴藕:ou|怕爬趴啪帕:pa|排派拍牌徘:pai|判盘盼攀叛潘:pan|旁胖庞乓:pang|跑泡炮抛袍:pao|配陪培赔佩沛:pei|喷盆:pen|碰朋鹏捧棚蓬膨:peng|批皮脾匹劈疲屁披僻:pi|片篇骗偏:pian|票漂飘瓢:piao|品频拼贫聘:pin|平评瓶凭苹屏:ping|破迫坡泼婆颇:po|普扑铺朴谱浦瀑:pu|起其期气七器奇齐企汽骑棋欺旗启弃漆妻戚:qi|恰掐:qia|前钱千浅签欠牵迁谦铅嵌歉:qian|枪墙抢腔呛:qiang|桥巧敲悄瞧乔侨翘:qiao|切且怯窃茄:qie|亲勤琴侵秦芹禽:qin|请情清青轻庆倾晴氢:qing|穷琼:qiong|求球秋丘囚邱:qiu|去取区曲趣趋驱屈渠娶:qu|全权劝泉拳券:quan|却确缺雀鹊:que|群裙:qun|然染燃冉:ran|让嚷壤:rang|绕扰饶:rao|热惹:re|人认任仁忍刃韧:ren|扔仍:reng|日:ri|容荣融绒溶熔:rong|肉柔揉:rou|如入乳儒辱:ru|软阮:ruan|瑞锐蕊:rui|润闰:run|若弱:ruo|撒洒萨:sa|赛塞腮:sai|三散伞:san|丧桑嗓:sang|扫嫂骚:sao|色涩瑟:se|森:sen|僧:seng|杀沙纱傻厦啥:sha|晒筛:shai|山善闪衫扇删陕珊:shan|上商伤尚赏:shang|少烧稍绍哨梢:shao|设社射舍蛇舌涉摄:she|谁:shei|身深神审甚申伸沈渗慎:shen|生声省胜升剩绳圣:sheng|是事时十实使市师试世始识石视食史示失式室势适释饰氏:shi|手受收首守售瘦授:shou|书数树术属输熟舒叔暑鼠梳蔬:shu|刷耍:shua|帅摔甩:shuai|栓拴:shuan|双爽霜:shuang|水睡税:shui|顺瞬:shun|说硕朔:shuo|四死思司私丝似寺撕:si|送松宋颂:song|搜艘:sou|素速诉宿俗塑苏肃:su|算酸蒜:suan|岁虽随碎穗遂:sui|损孙笋:sun|所锁缩索:suo|他她它塔踏塌:ta|太台态抬胎泰:tai|谈探坦碳摊贪滩毯:tan|堂糖躺汤唐塘烫:tang|套逃讨陶淘桃:tao|特:te|疼腾藤:teng|提题体替梯踢剃:ti|天田填甜添:tian|条跳挑:tiao|铁贴帖:tie|听停厅庭挺亭:ting|同通统痛童铜桶筒:tong|头投透偷:tou|图土突途徒涂吐兔:tu|团:tuan|推退腿褪:tui|吞屯:tun|脱托拖妥驼拓:tuo|挖娃瓦袜蛙:wa|外歪:wai|玩完万晚湾碗弯挽:wan|网往王望忘旺亡:wang|为位未委维卫围味微伟危威胃尾喂魏唯:wei|问文温闻稳吻纹:wen|翁嗡:weng|我握窝卧沃:wo|无物五务武午误舞屋雾污吴乌悟伍:wu|西息希习喜细吸洗戏稀席惜锡熙:xi|下夏吓虾峡侠狭霞:xia|先现线显限县险鲜闲献陷仙掀:xian|想向相香乡象响箱项像详享巷:xiang|小笑校效消销晓孝肖萧:xiao|些写谢鞋协斜歇携邪泄卸:xie|心新信辛欣薪锌:xin|性形星兴型姓醒幸刑:xing|兄胸雄熊凶:xiong|修休秀袖绣:xiu|需许续序须虚徐蓄叙绪:xu|选宣悬旋玄:xuan|学雪血削穴:xue|寻训迅讯旬循逊:xun|呀压牙雅亚押鸭崖哑:ya|眼烟研言严演验燕颜延沿盐岩炎宴厌掩艳:yan|样养洋阳央扬羊氧仰:yang|要药咬摇腰邀遥耀:yao|也夜业叶野页爷液冶:ye|一以已意义医易衣依移议异艺亿益译疑遗宜翼姨椅:yi|因音引印银阴隐饮瘾:yin|应英影营迎硬映赢婴:ying|哟:yo|用永勇拥涌泳咏:yong|有又由友油游右优邮犹幼诱:you|与于语育遇预雨鱼玉余域欲愈渔宇羽狱:yu|元原院愿远园员圆源缘怨:yuan|月越约阅跃岳:yue|运云允晕匀韵:yun|杂砸咋:za|在再载灾栽宰:zai|赞暂咱攒:zan|脏葬赃:zang|早造遭糟燥灶噪:zao|则责择泽:ze|贼:zei|怎:zen|增赠憎:zeng|炸扎渣闸眨诈榨:zha|摘窄债宅寨:zhai|战站展占盏斩崭:zhan|张章掌账胀障涨丈帐:zhang|找照着召赵招罩爪兆:zhao|这者折哲浙遮:zhe|真针阵镇震珍诊振斟:zhen|正整争证政征症蒸挣睁:zheng|之只知制直指志治支织值纸止致质职置枝汁殖滞:zhi|中种终钟众忠肿仲:zhong|周州洲轴舟粥咒皱:zhou|主住注助猪竹逐筑煮柱嘱驻铸:zhu|抓:zhua|拽:zhuai|转专砖赚:zhuan|装状庄撞壮妆:zhuang|追坠缀锥:zhui|准:zhun|桌捉卓啄琢:zhuo|子自字资紫仔姿滋籽:zi|总宗纵综踪棕:zong|走奏揍:zou|组足族祖阻租卒:zu|钻纂:zuan|最罪嘴醉:zui|尊遵:zun|作做坐左座昨佐:zuo";
}
