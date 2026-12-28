# بروتوكول الاستقبال | AboEzzat Cast ↔ Receiver

هذه الوثيقة توثق العقد الأمني الحالي الذي يستخدمه Android Receiver وAboEzzat Cast. يجب تنفيذ التوافق في مستودع Windows دون تغيير مستودعي Android Receiver أو Cast.

## النقل وهوية الريسيفر

- Android Receiver يستقبل واجهة التحكم عبر TLS فقط على منفذ الريسيفر المضبوط (الافتراضي 8081).
- هوية TLS شهادة EC ثابتة لكل تثبيت، وبصمتها SHA-256 للشهادة DER ثم Base64URL دون padding.
- Cast يقرأ البصمة من QR ويثبتها قبل الاتصال. لا يجوز قبول شهادة مختلفة تلقائيًا أو الرجوع إلى HTTP عند فشل TLS.
- QR يحتوي JSON بالحقول: `type=aboezzat_receiver_pair`, `version=1`, `host`, `port`, `code`, `fingerprint`, `name`.

## الربط الأولي

- رمز الربط ثمانية أرقام، صالح لخمس دقائق، وبحد أقصى خمس محاولات فاشلة.
- الطلب: `POST /pair` عبر HTTPS مع `Content-Type: application/json`.
- جسم الطلب يحتوي `code` و`client_id`، وقد يحتوي `cast_fingerprint`.
- النجاح يعيد JSON يتضمن `paired: true` و`secret`.
- المفتاح السري منفصل لكل تثبيت Cast، ويُخزن مشفرًا في Android Receiver. لا يُرسل في URL ولا يُقبل رمز الربط في GET أو query string.

## توقيع الطلبات بعد الربط

كل طلب HTTPS بعد الربط يحمل:
- `X-AboEzzat-Time`: وقت Unix بالمللي ثانية.
- `X-AboEzzat-Nonce`: قيمة فريدة.
- `X-AboEzzat-Signature`: توقيع HMAC-SHA256 بصيغة Base64URL دون padding.
- `X-AboEzzat-Client`: معرّف تثبيت Cast.

النص القانوني الموقّع، مع فواصل newline حرفية:

```text
UPPERCASE_METHOD
/path-and-query
BASE64URL(SHA256(raw-request-body))
timestamp
nonce
client-id
```

يُحذف سطر client-id فقط في الطلبات القديمة التي لا ترسل هذا الحقل. المفتاح هو نص السر الذي أعاده الربط، ويستخدم HMAC-SHA256. يجب مقارنة التوقيع بطريقة ثابتة الزمن.

قواعد التحقق الحالية:
- فرق الوقت لا يتجاوز 90 ثانية في أي اتجاه.
- nonce طوله من 16 إلى 80 حرفًا.
- نافذة منع إعادة التشغيل تحتفظ بالـ nonces لمدة 120 ثانية، وتُحفظ عبر إعادة تشغيل الخدمة.
- الحد الأقصى للنافذة 4096 nonce.
- لا يُستهلك nonce إلا بعد صحة التوقيع.

## واجهات التحكم المعروفة

- `POST /play`: استقبال رابط الوسائط وبيانات الرؤوس.
- `POST /queue`: استقبال عناصر قائمة التشغيل.
- `POST /pair`: الربط الأولي فقط، ولا يحتاج توقيعًا سابقًا لكنه يحتاج TLS مثبت البصمة ورمزًا صالحًا.
- `POST /share/chunk` و`POST /share/finish`: نقل ملفات داخلي مرتبط بالربط.

الأوامر القديمة عبر query مثل `/?command=stop` و`/?command=status` ما زالت جزءًا من توافق HTTP القديم، لكنها ليست بديلًا عن واجهة التحكم الموقعة الحديثة.

## حالة Windows الحالية والفجوة المعروفة

Windows Receiver الحالي يستمع إلى HTTP على المنفذ 8081 ويدعم استقبال الوسائط والأوامر القديمة. لكنه حتى هذه المرحلة لا يقدم TLS مثبت البصمة، ولا QR pairing، ولا التحقق من HMAC؛ لذلك لا نعتبره متوافقًا أمنيًا مع إصدار AboEzzat Cast الحالي حتى تنفيذ هذه الطبقات واختبارها فعليًا.

أُضيفت وحدة مستقلة `ReceiverRequestAuthenticator` لاختبار صيغة HMAC والتحقق من الوقت ومنع إعادة استخدام nonce مع تخزين دائم. هذه الوحدة تأسيسية وليست مدمجة بعد في مستمع الشبكة، ولا تجعل Windows آمنًا أو متوافقًا بمفردها.

## متطلبات إكمال التوافق

1. شهادة EC مستقرة لكل تثبيت Windows وبصمة SHA-256 متوافقة مع تنسيق QR.
2. نقل TLS على المنفذ الذي يعلنه QR، مع الحفاظ على مسار استقبال HTTP القديم للأجهزة/التطبيقات التي تحتاجه دون خفض أمان Cast.
3. شاشة رمز ربط وQR بنفس بنية Android، مع صلاحية خمس دقائق وحد المحاولات.
4. تخزين أسرار العملاء بأمان، وربط السر بمعرّف client_id.
5. دمج التحقق من التوقيع ومنع إعادة التشغيل في مسار الطلب قبل تنفيذ أي أمر أو تغيير حالة.
6. اختبار ربط وتشغيل حقيقي من AboEzzat Cast على Windows؛ نجاح البناء وحده لا يثبت التوافق.

## المصادر

- [Android Receiver server](https://github.com/mohamedezzat19/AboEzzat-Receiver/blob/main/app/src/main/java/com/aboezzat/receiver/ReceiverServerService.java)
- [Android Receiver TLS identity](https://github.com/mohamedezzat19/AboEzzat-Receiver/blob/main/app/src/main/java/com/aboezzat/receiver/ReceiverTlsIdentity.java)
- [Android Receiver pairing UI](https://github.com/mohamedezzat19/AboEzzat-Receiver/blob/main/app/src/main/java/com/aboezzat/receiver/MainActivity.java)
- [AboEzzat Cast API client](https://github.com/mohamedezzat19/AboEzzat-Cast/blob/main/app/src/main/java/com/aboezzat/share/ReceiverApiClient.java)
