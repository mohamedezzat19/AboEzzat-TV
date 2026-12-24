# تمرير ترويسات HTTP إلى مشغل Windows

## الحالة الحالية — 28 نوفمبر 2026

طبقة الوسيط المحلية **منفذة** في `windows/MediaHeaderProxy.cs`. شملها بناء Windows #85 بعد إصلاح حد HLS في commit `76ff76ce2492443d2c8093299d2d76fc8c3bf54c`. وفي #86 أُضيف فحص انحدار حد الحجم إلى Workflow واجتاز قبل التغليف.

- [بناء Windows #85](https://github.com/mohamedezzat19/AboEzzat-TV/actions/runs/46127164869)
- [بناء Windows #86 مع فحص HLS](https://github.com/mohamedezzat19/AboEzzat-TV/actions/runs/46156008721)
- [مصدر MediaHeaderProxy.cs](../windows/MediaHeaderProxy.cs)

في #86 نجح فحص حد حجم قائمة HLS، ثم Restore وPublish وInno Setup ورفع المثبّت. هذا يثبت سلوك دالة القراءة المحدودة في الاختبار الآلي، ولا يثبت تشغيل MP4/HLS أو وصول كل الترويسات إلى خادم بث حقيقي.

## لماذا توجد الطبقة؟

يستخدم المشروع `LibVLCSharp.WPF 3.10.2` و`VideoLAN.LibVLC.Windows 3.0.24`. خيارات LibVLC الحالية في `VlcPlaybackPrototype.xaml.cs` تشمل User-Agent وReferer، لكن لا ينبغي افتراض أن خيارًا غير موثق مثل `:http-header=...` سيطبق ترويسات اعتباطية على طلبات HLS التابعة.

لذلك يمرر Windows بعض الوسائط عبر HTTP proxy محلي على Loopback قبل تسليمها إلى LibVLC.

## ما ينفذه الكود حاليًا

1. ينشئ `CreateSession` جلسة ذات معرّف عشوائي، ويشغّل خادم TCP على `127.0.0.1` ومنفذ محلي عشوائي.
2. يقبل الوسيط طلبات GET وHEAD فقط، بحد أقصى 24 عميلًا متزامنًا، و32 KiB لترويسات الطلب المحلي، ومهلة 15 ثانية لقراءة الطلب المحلي.
3. يجلب المصدر عبر HTTP/HTTPS باستخدام `HttpClient` مع إيقاف التحويل التلقائي؛ ويتبع حتى 8 تحويلات HTTP صراحةً، مع مهلة 45 ثانية للحصول على ترويسات استجابة المصدر.
4. يمرر ترويسات المصدر المسموح بها مثل User-Agent وReferer وOrigin وAccept وAccept-Language، ويستبعد ترويسات hop-by-hop.
5. يقيّد Cookie إلى الأصل الذي استُخرج من Origin، أو Referer عند غياب Origin، أو أصل رابط الوسائط عند غيابهما. وتُقيّد Authorization ومفاتيح API والترويسات الحساسة الأخرى إلى أصل رابط الوسائط.
6. يمرر Range وIf-Range وIf-None-Match وIf-Modified-Since، ويعيد بعض ترويسات الاستجابة المهمة مثل Content-Range وAccept-Ranges وETag وLast-Modified.
7. يعيد كتابة روابط HLS النسبية والمطلقة الموجودة في أسطر الوسائط وسمات URI داخل الوسوم إلى عناوين Loopback؛ ويشمل ذلك القوائم الفرعية والمقاطع ومفاتيح التشفير وخرائط التهيئة عندما تكون ممثلة بهذه الصيغ.
8. تُزال جلسة الوسيط عند التخلص من كائن Session الذي يملكه مسار التشغيل.

## حدود معروفة ومخاطر لم تُحل بعد

- **حد حجم HLS:** عولج في commit `76ff76ce`: يرفض Content-Length المعلن الأكبر من 4 MiB قبل القراءة، ويستخدم `ReadBoundedAsync` لوقف القراءة عند أول بايت يتجاوز الحد. اجتاز harness الانحدار هذا السلوك في Actions #86؛ الاختبار يغطي الدالة وحدها ولا يثبت مسار HTTP الكامل.
- **حماية SSRF غير مكتملة:** التحقق الحالي `IsHttpUri` يرفض المخططات غير HTTP/HTTPS فقط. التحويلات وروابط HLS التابعة يمكن أن تشير إلى loopback أو عناوين خاصة/داخلية؛ لا توجد حتى الآن سياسة تحقق من عناوين IP بعد DNS أو من وجهة كل تحويل. يجب إضافة سياسة وجهات آمنة، مع قرار صريح حول السماح بمصادر LAN التي يرسلها المستخدم عمدًا، قبل اعتبار الوسيط آمنًا للاستخدام الواسع.
- لا توجد إعادة كتابة DASH/MPD.
- لا يعيد الوسيط حاليًا تمرير كل ترويسات الاستجابة، ومنها Set-Cookie، ولا يدير Cookie jar تلقائيًا.
- سياسة Cookie الحالية محافظة: لا ترسل Cookie إلى CDN مختلف لمجرد أن المصدر أعاد توجيه الطلب إليه. قد تتطلب بعض الخدمات سياسة نطاقات موثقة بدل توسيع الإرسال عشوائيًا.
- دعم Range مرّره الكود وأعاد بعض الترويسات، لكن لم يثبت بعد باختبار خادم HTTP تجريبي أن استجابة 206 وContent-Range وحالات 416 تعمل كما ينبغي.
- يوجد `windows.Tests` كـconsole regression harness مرتبط مباشرة بملف `MediaHeaderProxy.cs`. يشغله Workflow الأساسي #86 باستخدام `dotnet run --project windows.Tests/AboEzzatReceiver.Windows.Tests.csproj --configuration Release`. يغطي حاليًا حد حجم قائمة HLS فقط؛ لا يختبر الترويسات أو Range أو إعادة كتابة HLS أو SSRF. Workflow التحقق الإضافي ما زال يعيد بناء المثبّت ولا يمثل اختبار Proxy.

## الاختبارات المطلوبة قبل إعلان التوافق

- خادم HTTP محلي تجريبي يتحقق من وصول Origin وReferer وAccept وAccept-Language وUser-Agent وCookie وAuthorization، مع التأكد من عدم تسريب الترويسات الحساسة إلى أصل آخر بعد التحويل.
- MP4: طلب Range، واستجابة 206، وContent-Range، وIf-Range، وحالة 416.
- HLS: Master playlist، variant playlist، segments، EXT-X-KEY، EXT-X-MAP، URI نسبي ومطلق، وتحويلات HTTP.
- اختبار خادم HTTP محلي يرسل قائمة HLS أكبر من 4 MiB بطول معلن أو chunked؛ والتأكد من أن مسار HTTP يوقف القراءة ويغلق الاستجابة دون buffering زائد. (اختبار الدالة وحدها اجتاز في #86.)
- رفض تحويل أو رابط HLS تابع إلى loopback أو عنوان داخلي غير مصرح به، مع اختبار مصادر LAN المصرح بها صراحة.
- إلغاء الجلسة عند تغيير الفيديو أو إيقافه، وقطع عميل بطيء، وعدم تسريب الموارد بعد الإلغاء.

## المراجع

- LibVLCSharp Media.AddOption: https://docs.videolan.me/libvlcsharp/api/LibVLCSharp.Shared.Media.html
- إرشادات خيارات LibVLC: https://docs.videolan.me/libvlcsharp/docs/how_do_I_do_X.html
- LibVLC media API: https://videolan.videolan.me/vlc/master/group__libvlc__media.html
